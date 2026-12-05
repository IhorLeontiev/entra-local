import type { ResolvedDirectory } from '../config/directoryFile.js';
import type { Database } from './db.js';
import { transaction } from './db.js';
import { verifySecret } from './hashing.js';
import type { Repositories } from './repositories/index.js';
import type { Clock, Row } from './util.js';
import { optStr, reqStr } from './util.js';

/**
 * Apply a validated declarative directory file (spec #29) to the store.
 *
 * - The file is authoritative for every entity it declares, including child collections.
 * - Entities recorded in `directory_applied` by an earlier apply but no longer declared are pruned
 *   (with their dependents). Entities never applied from the file are never touched.
 * - A row that was not applied from the file but has a declared id is adopted (updated + tracked).
 *   A row that only matches on the natural key (user UPN, app `appIdUri`) cannot be adopted — ids
 *   are token `oid`/`aud` values — and raises {@link DirectoryConflictError}.
 * - An omitted password / secret value keeps the stored hash.
 *
 * Composed here (and in `store.ts`) rather than in `seed.ts` / `reset.ts`.
 */

/** The file cannot be applied to the current database (maps to 409 on the admin routes). */
export class DirectoryConflictError extends Error {
  constructor(message: string) {
    super(message);
    this.name = 'DirectoryConflictError';
  }
}

export interface DirectoryKindCounts {
  created: number;
  updated: number;
  adopted: number;
  pruned: number;
}

export interface DirectoryApplyResult {
  users: DirectoryKindCounts;
  groups: DirectoryKindCounts;
  apps: DirectoryKindCounts;
  /** Rows created across all kinds (used as `SeedResult.inserted`). */
  created: number;
  warnings: string[];
}

export interface ApplyDirectoryOptions {
  tenantId: string;
  issuer: string;
}

type Kind = 'user' | 'group' | 'app';

const emptyCounts = (): DirectoryKindCounts => ({ created: 0, updated: 0, adopted: 0, pruned: 0 });

/**
 * Fail when the persisted tenant row differs from the configured tenant. (Without this check
 * `tenants.getDefault()` silently returns the oldest row and issued tokens would carry the wrong
 * `tid`.) A database with no tenant row passes.
 */
export function assertTenantMatches(db: Database, tenantId: string, source: string): void {
  const rows = db.prepare('SELECT id FROM tenants ORDER BY created_at, id').all() as Row[];
  if (rows.length === 0) return;
  const ids = rows.map((r) => reqStr(r, 'id'));
  if (ids.some((id) => id.toLowerCase() === tenantId.toLowerCase())) return;
  throw new DirectoryConflictError(
    `The database already belongs to tenant ${ids.join(', ')}, but the configured tenant is ` +
      `${tenantId} (directory file ${source}). Fix: set TENANT_ID / the file's tenant.id to ` +
      `${ids[0]}, or start with a new database (delete the file at DB_PATH).`,
  );
}

/** Apply `directory` in one transaction. Throws {@link DirectoryConflictError} (rolled back). */
export function applyDirectory(
  db: Database,
  clock: Clock,
  repos: Repositories,
  directory: ResolvedDirectory,
  options: ApplyDirectoryOptions,
): DirectoryApplyResult {
  return transaction(db, () => run(db, clock, repos, directory, options));
}

function run(
  db: Database,
  clock: Clock,
  repos: Repositories,
  directory: ResolvedDirectory,
  options: ApplyDirectoryOptions,
): DirectoryApplyResult {
  const now = clock();
  const src = directory.sourcePath;
  const result: DirectoryApplyResult = {
    users: emptyCounts(),
    groups: emptyCounts(),
    apps: emptyCounts(),
    created: 0,
    warnings: [...directory.warnings],
  };

  // --- tenant ----------------------------------------------------------------------------------
  assertTenantMatches(db, options.tenantId, src);
  const tenant = repos.tenants.get(options.tenantId);
  if (!tenant) {
    db.prepare(
      'INSERT INTO tenants (id, display_name, issuer, created_at) VALUES (?, ?, ?, ?)',
    ).run(options.tenantId, directory.tenant.displayName ?? 'Entra Local', options.issuer, now);
  } else if (
    directory.tenant.displayName !== undefined &&
    directory.tenant.displayName !== tenant.displayName
  ) {
    db.prepare('UPDATE tenants SET display_name = ? WHERE id = ?').run(
      directory.tenant.displayName,
      tenant.id,
    );
  }

  // --- tracking --------------------------------------------------------------------------------
  const tracked = (kind: Kind): Set<string> =>
    new Set(
      (db.prepare('SELECT id FROM directory_applied WHERE kind = ?').all(kind) as Row[]).map((r) =>
        reqStr(r, 'id'),
      ),
    );
  const trackedUsers = tracked('user');
  const trackedGroups = tracked('group');
  const trackedApps = tracked('app');

  // --- prune (before upsert so a changed id for the same UPN / appIdUri can be re-created) ------
  const untrack = db.prepare('DELETE FROM directory_applied WHERE kind = ? AND id = ?');

  const declaredGroups = new Set(directory.groups.map((g) => g.id));
  for (const id of trackedGroups) {
    if (declaredGroups.has(id)) continue;
    if (repos.groups.delete(id)) result.groups.pruned++; // group_members cascade
    untrack.run('group', id);
  }
  const declaredUsers = new Set(directory.users.map((u) => u.id));
  for (const id of trackedUsers) {
    if (declaredUsers.has(id)) continue;
    // authorization_codes / refresh_tokens reference users without ON DELETE CASCADE.
    db.prepare('DELETE FROM authorization_codes WHERE user_id = ?').run(id);
    db.prepare('DELETE FROM refresh_tokens WHERE user_id = ?').run(id);
    db.prepare('DELETE FROM device_codes WHERE user_id = ?').run(id);
    if (repos.users.delete(id)) result.users.pruned++; // sessions + memberships cascade
    untrack.run('user', id);
  }
  const declaredApps = new Set(directory.apps.map((a) => a.appId));
  for (const id of trackedApps) {
    if (declaredApps.has(id)) continue;
    db.prepare('DELETE FROM authorization_codes WHERE app_id = ?').run(id);
    db.prepare('DELETE FROM refresh_tokens WHERE app_id = ?').run(id);
    db.prepare('DELETE FROM device_codes WHERE app_id = ?').run(id);
    if (repos.apps.delete(id)) result.apps.pruned++; // redirect URIs, secrets, scopes, roles cascade
    untrack.run('app', id);
  }

  const track = db.prepare(
    'INSERT INTO directory_applied (kind, id, applied_at) VALUES (?, ?, ?) ' +
      'ON CONFLICT(kind, id) DO UPDATE SET applied_at = excluded.applied_at',
  );
  const conflict = (message: string): never => {
    throw new DirectoryConflictError(`Cannot apply directory file ${src}: ${message}`);
  };

  // --- users -----------------------------------------------------------------------------------
  for (const u of directory.users) {
    const otherWithUpn = db
      .prepare(
        'SELECT id FROM users WHERE lower(user_principal_name) = lower(?) AND id != ? LIMIT 1',
      )
      .get(u.userPrincipalName, u.id) as Row | undefined;
    if (otherWithUpn) {
      const existingId = reqStr(otherWithUpn, 'id');
      conflict(
        `user '${u.userPrincipalName}' is declared with id ${u.id}, but the database already has a ` +
          `user with that userPrincipalName and id ${existingId} (not applied from the file). ` +
          `User ids are token 'oid' values and cannot be changed. Fix: set the file's id to ` +
          `${existingId}, delete that user (portal, or DELETE /admin/api/users/${existingId}), or ` +
          `reset the database (POST /admin/api/reset).`,
      );
    }

    const existing = repos.users.getById(u.id);
    if (!existing) {
      repos.users.create({
        id: u.id,
        tenantId: options.tenantId,
        userPrincipalName: u.userPrincipalName,
        displayName: u.displayName,
        givenName: u.givenName,
        surname: u.surname,
        mail: u.mail,
        password: u.password ?? null,
        accountEnabled: u.accountEnabled,
      });
      result.users.created++;
    } else {
      if (!trackedUsers.has(u.id)) result.users.adopted++;
      let changed =
        existing.userPrincipalName !== u.userPrincipalName ||
        existing.displayName !== u.displayName ||
        existing.givenName !== u.givenName ||
        existing.surname !== u.surname ||
        existing.mail !== u.mail ||
        existing.accountEnabled !== u.accountEnabled;
      const passwordChanged =
        u.password !== undefined && !repos.users.verifyPassword(u.id, u.password);
      changed ||= passwordChanged;
      if (changed) {
        repos.users.update(u.id, {
          userPrincipalName: u.userPrincipalName,
          displayName: u.displayName,
          givenName: u.givenName,
          surname: u.surname,
          mail: u.mail,
          accountEnabled: u.accountEnabled,
          ...(passwordChanged ? { password: u.password } : {}),
        });
        if (trackedUsers.has(u.id)) result.users.updated++;
      }
    }
    track.run('user', u.id, now);
  }

  // --- groups ----------------------------------------------------------------------------------
  for (const g of directory.groups) {
    const existing = repos.groups.getById(g.id);
    if (!existing) {
      repos.groups.create({
        id: g.id,
        tenantId: options.tenantId,
        displayName: g.displayName,
        description: g.description,
      });
      result.groups.created++;
    } else {
      if (!trackedGroups.has(g.id)) result.groups.adopted++;
      if (existing.displayName !== g.displayName || existing.description !== g.description) {
        repos.groups.update(g.id, { displayName: g.displayName, description: g.description });
        if (trackedGroups.has(g.id)) result.groups.updated++;
      }
    }
    // Members are reconciled to exactly the file.
    const current = repos.groups.listMembers(g.id).map((m) => m.id);
    const wanted = new Set(g.members);
    let membersChanged = false;
    for (const id of current) {
      if (!wanted.has(id)) {
        repos.groups.removeMember(g.id, id);
        membersChanged = true;
      }
    }
    const have = new Set(current);
    for (const id of g.members) {
      if (!have.has(id)) {
        repos.groups.addMember(g.id, id);
        membersChanged = true;
      }
    }
    if (membersChanged && existing && trackedGroups.has(g.id)) result.groups.updated++;
    track.run('group', g.id, now);
  }

  // --- apps ------------------------------------------------------------------------------------
  for (const a of directory.apps) {
    if (a.appIdUri !== null) {
      const otherWithUri = db
        .prepare(
          'SELECT app_id FROM app_registrations WHERE lower(app_id_uri) = lower(?) AND app_id != ? LIMIT 1',
        )
        .get(a.appIdUri, a.appId) as Row | undefined;
      if (otherWithUri) {
        const existingId = reqStr(otherWithUri, 'app_id');
        conflict(
          `app '${a.displayName}' is declared with appId ${a.appId} and appIdUri '${a.appIdUri}', ` +
            `but the database already has an app with that appIdUri and appId ${existingId} (not ` +
            `applied from the file). App ids cannot be changed. Fix: set the file's appId to ` +
            `${existingId}, delete that app (portal, or DELETE /admin/api/apps/${existingId}), or ` +
            `reset the database (POST /admin/api/reset).`,
        );
      }
    }

    const existing = repos.apps.getByAppId(a.appId);
    let changed = false;
    if (!existing) {
      repos.apps.create({
        appId: a.appId,
        tenantId: options.tenantId,
        displayName: a.displayName,
        isConfidential: a.isConfidential,
        appIdUri: a.appIdUri,
        optionalClaims: a.optionalClaims,
        groupMembershipClaims: a.groupMembershipClaims,
        groupOverageLimit: a.groupOverageLimit,
      });
      result.apps.created++;
    } else {
      if (!trackedApps.has(a.appId)) result.apps.adopted++;
      if (
        existing.displayName !== a.displayName ||
        existing.isConfidential !== a.isConfidential ||
        existing.appIdUri !== a.appIdUri ||
        existing.groupMembershipClaims !== a.groupMembershipClaims ||
        existing.groupOverageLimit !== a.groupOverageLimit ||
        JSON.stringify(existing.optionalClaims) !== JSON.stringify(a.optionalClaims)
      ) {
        repos.apps.update(a.appId, {
          displayName: a.displayName,
          isConfidential: a.isConfidential,
          appIdUri: a.appIdUri,
          optionalClaims: a.optionalClaims,
          groupMembershipClaims: a.groupMembershipClaims,
          groupOverageLimit: a.groupOverageLimit,
        });
        changed = true;
      }
    }

    // Redirect URIs: exactly the file.
    const wantedUris = new Map(a.redirectUris.map((r) => [r.uri, r.type]));
    for (const cur of repos.apps.listRedirectUris(a.appId)) {
      if (!wantedUris.has(cur.uri)) {
        repos.apps.removeRedirectUri(a.appId, cur.uri);
        changed = true;
      } else if (wantedUris.get(cur.uri) !== cur.type) {
        db.prepare('UPDATE app_redirect_uris SET type = ? WHERE id = ?').run(
          wantedUris.get(cur.uri) as string,
          cur.id,
        );
        changed = true;
      }
    }
    const haveUris = new Set(repos.apps.listRedirectUris(a.appId).map((r) => r.uri));
    for (const r of a.redirectUris) {
      if (!haveUris.has(r.uri)) {
        repos.apps.addRedirectUri(a.appId, r.uri, r.type);
        changed = true;
      }
    }

    // Scopes: keep rows whose (id, value) match, drop the rest, then add/update declared ones.
    const scopeKey = (id: string, value: string): string => `${id}\u0000${value}`;
    const wantedScopes = new Map(a.scopes.map((s) => [scopeKey(s.id, s.value), s]));
    for (const cur of repos.apps.listScopes(a.appId)) {
      if (!wantedScopes.has(scopeKey(cur.id, cur.value))) {
        repos.apps.removeScope(a.appId, cur.id);
        changed = true;
      }
    }
    const haveScopes = new Map(repos.apps.listScopes(a.appId).map((s) => [s.id, s]));
    for (const s of a.scopes) {
      const cur = haveScopes.get(s.id);
      if (!cur) {
        repos.apps.addScope(a.appId, {
          id: s.id,
          value: s.value,
          adminConsentDisplayName: s.adminConsentDisplayName,
          isEnabled: s.isEnabled,
        });
        changed = true;
      } else if (
        cur.adminConsentDisplayName !== s.adminConsentDisplayName ||
        cur.isEnabled !== s.isEnabled
      ) {
        repos.apps.updateScope(a.appId, s.id, {
          adminConsentDisplayName: s.adminConsentDisplayName,
          isEnabled: s.isEnabled,
        });
        changed = true;
      }
    }

    // App roles: same strategy as scopes.
    const wantedRoles = new Map(a.appRoles.map((r) => [scopeKey(r.id, r.value), r]));
    for (const cur of repos.apps.listRoles(a.appId)) {
      if (!wantedRoles.has(scopeKey(cur.id, cur.value))) {
        repos.apps.removeRole(a.appId, cur.id);
        changed = true;
      }
    }
    const haveRoles = new Map(repos.apps.listRoles(a.appId).map((r) => [r.id, r]));
    for (const r of a.appRoles) {
      const cur = haveRoles.get(r.id);
      if (!cur) {
        repos.apps.addRole(a.appId, {
          id: r.id,
          value: r.value,
          displayName: r.displayName,
          allowedMemberTypes: r.allowedMemberTypes,
          isEnabled: r.isEnabled,
        });
        changed = true;
      } else if (
        cur.displayName !== r.displayName ||
        cur.allowedMemberTypes !== r.allowedMemberTypes ||
        cur.isEnabled !== r.isEnabled
      ) {
        repos.apps.updateRole(a.appId, r.id, {
          displayName: r.displayName,
          allowedMemberTypes: r.allowedMemberTypes,
          isEnabled: r.isEnabled,
        });
        changed = true;
      }
    }

    // Secrets: exactly the file; an omitted value keeps the stored hash.
    const wantedSecrets = new Map(a.secrets.map((s) => [s.id, s]));
    for (const cur of repos.apps.listSecrets(a.appId)) {
      if (!wantedSecrets.has(cur.id)) {
        repos.apps.removeSecret(a.appId, cur.id);
        changed = true;
      }
    }
    const haveSecrets = new Map(repos.apps.listSecrets(a.appId).map((s) => [s.id, s]));
    for (const s of a.secrets) {
      const cur = haveSecrets.get(s.id);
      if (!cur) {
        if (s.value === undefined) {
          result.warnings.push(
            `apps '${a.appId}' secret '${s.displayName}' has no value and no existing secret to keep; skipped`,
          );
          continue;
        }
        repos.apps.addSecret(a.appId, {
          id: s.id,
          displayName: s.displayName,
          plaintext: s.value,
          expiresAt: s.expiresAt,
        });
        changed = true;
        continue;
      }
      const hashRow = db
        .prepare('SELECT secret_hash FROM app_secrets WHERE id = ? AND app_id = ?')
        .get(s.id, a.appId) as Row;
      const valueChanged =
        s.value !== undefined && !verifySecret(s.value, optStr(hashRow, 'secret_hash') ?? '');
      if (valueChanged) {
        // Re-create under the same id so the hash and hint are rewritten by the repository.
        repos.apps.removeSecret(a.appId, s.id);
        repos.apps.addSecret(a.appId, {
          id: s.id,
          displayName: s.displayName,
          plaintext: s.value as string,
          expiresAt: s.expiresAt,
        });
        changed = true;
      } else if (cur.displayName !== s.displayName || cur.expiresAt !== s.expiresAt) {
        db.prepare('UPDATE app_secrets SET display_name = ?, expires_at = ? WHERE id = ?').run(
          s.displayName,
          s.expiresAt,
          s.id,
        );
        changed = true;
      }
    }

    if (changed && existing && trackedApps.has(a.appId)) result.apps.updated++;
    track.run('app', a.appId, now);
  }

  result.created = result.users.created + result.groups.created + result.apps.created;
  return result;
}
