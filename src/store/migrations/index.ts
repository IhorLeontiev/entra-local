import type { Database } from '../db.js';
import { transaction } from '../db.js';
import type { Clock } from '../util.js';
import { MIGRATION_001_INITIAL } from './migration-001-initial.js';
import { MIGRATION_002_TOKEN_CONFIG } from './migration-002-token-config.js';
import { MIGRATION_1001_DIRECTORY_APPLIED } from './migration-1001-directory-applied.js';
import { MIGRATION_1002_CIAM_DIRECTORY } from './migration-1002-ciam-directory.js';
import { MIGRATION_1003_APP_ACCESS_TOKEN_VERSION } from './migration-1003-app-access-token-version.js';
import { MIGRATION_1004_FEDERATED_IDP } from './migration-1004-federated-idp.js';
import { MIGRATION_1005_AUTH_CODE_AMR } from './migration-1005-auth-code-amr.js';
import { MIGRATION_1006_AUTH_CODE_AUTH_TIME } from './migration-1006-auth-code-auth-time.js';
import { MIGRATION_1007_SESSION_AMR } from './migration-1007-session-amr.js';

/** A forward-only migration: a version number and the SQL that brings the schema to it. */
export interface Migration {
  version: number;
  name: string;
  sql: string;
}

/**
 * Ordered list of forward-only migrations. Append new entries; never edit or reorder existing.
 *
 * Versions 1-999 are reserved for upstream entra-local; this fork's own migrations start at 1001 so
 * that an upstream migration can never collide with a fork one. The runner records each name and
 * refuses to start when a recorded name differs from the code's name for that version.
 */
export const MIGRATIONS: readonly Migration[] = [
  { version: 1, name: 'initial', sql: MIGRATION_001_INITIAL },
  { version: 2, name: 'token-config', sql: MIGRATION_002_TOKEN_CONFIG },
  { version: 1001, name: 'directory-applied', sql: MIGRATION_1001_DIRECTORY_APPLIED },
  { version: 1002, name: 'ciam-directory', sql: MIGRATION_1002_CIAM_DIRECTORY },
  { version: 1003, name: 'app-access-token-version', sql: MIGRATION_1003_APP_ACCESS_TOKEN_VERSION },
  { version: 1004, name: 'federated-idp', sql: MIGRATION_1004_FEDERATED_IDP },
  { version: 1005, name: 'auth-code-amr', sql: MIGRATION_1005_AUTH_CODE_AMR },
  { version: 1006, name: 'auth-code-auth-time', sql: MIGRATION_1006_AUTH_CODE_AUTH_TIME },
  { version: 1007, name: 'session-amr', sql: MIGRATION_1007_SESSION_AMR },
];

/** Versions whose pre-name rows (written before `schema_migrations.name` existed) are known to be upstream's. */
const UPSTREAM_VERSIONS_WITHOUT_NAME = new Set([1, 2]);

/**
 * Before the 1001+ range existed, this fork recorded its two migrations as versions 3 and 4 (with
 * no name). Each is recognised by the table it created and renumbered in place. A row 3/4 without
 * that table belongs to some other lineage (for example upstream's `user-app-roles`) and falls
 * through to the mismatch error.
 */
const LEGACY_FORK_VERSIONS: readonly { from: number; to: number; name: string; table: string }[] = [
  { from: 3, to: 1001, name: 'directory-applied', table: 'directory_applied' },
  { from: 4, to: 1002, name: 'ciam-directory', table: 'user_identities' },
];

/** Ensure the migration-tracking table exists and carries the `name` column (added idempotently). */
function ensureMigrationsTable(db: Database): void {
  db.exec(`
    CREATE TABLE IF NOT EXISTS schema_migrations (
      version    INTEGER PRIMARY KEY,
      applied_at INTEGER NOT NULL,
      name       TEXT
    );
  `);
  const columns = db.prepare('PRAGMA table_info(schema_migrations)').all();
  if (!columns.some((c) => c.name === 'name')) {
    try {
      db.exec('ALTER TABLE schema_migrations ADD COLUMN name TEXT');
    } catch (err) {
      // A concurrent boot may have added the column between the check and the ALTER.
      if (!(err instanceof Error) || !/duplicate column name/i.test(err.message)) throw err;
    }
  }
}

function tableExists(db: Database, table: string): boolean {
  return (
    db.prepare("SELECT 1 AS x FROM sqlite_master WHERE type = 'table' AND name = ?").get(table) !==
    undefined
  );
}

function mismatchError(
  version: number,
  recorded: string | null,
  expected: string | undefined,
): Error {
  const found = recorded === null ? 'no recorded name' : `"${recorded}"`;
  const want =
    expected === undefined ? 'no such migration in this build' : `"${expected}" in this build`;
  return new Error(
    `Database migration ${version} does not match this build: it has ${found}, expected ${want}. ` +
      `The database was created by a different version or lineage of entra-local. ` +
      `Delete the database file (DB_PATH, default ./data/entra-local.db) or point DB_PATH at a fresh file ` +
      `(a directory file, SEED_FILE, restores its data on the next start).`,
  );
}

/**
 * Verify the recorded migrations against the code, fail fast on a mismatch, and heal what is safe:
 * rows 1-2 without a name get theirs, and legacy fork rows 3/4 are renumbered to 1001/1002.
 */
function reconcileApplied(db: Database): void {
  const byVersion = new Map(MIGRATIONS.map((m) => [m.version, m.name]));
  transaction(db, () => {
    const rows = () =>
      db.prepare('SELECT version, name FROM schema_migrations').all() as {
        version: number;
        name: string | null;
      }[];

    for (const legacy of LEGACY_FORK_VERSIONS) {
      const row = rows().find((r) => Number(r.version) === legacy.from);
      const hasNewRow = rows().some((r) => Number(r.version) === legacy.to);
      if (
        row &&
        !hasNewRow &&
        (row.name === null || row.name === legacy.name) &&
        tableExists(db, legacy.table)
      ) {
        db.prepare('UPDATE schema_migrations SET version = ?, name = ? WHERE version = ?').run(
          legacy.to,
          legacy.name,
          legacy.from,
        );
      }
    }

    for (const row of rows()) {
      const version = Number(row.version);
      const expected = byVersion.get(version);
      if (row.name === null) {
        if (expected !== undefined && UPSTREAM_VERSIONS_WITHOUT_NAME.has(version)) {
          db.prepare('UPDATE schema_migrations SET name = ? WHERE version = ?').run(
            expected,
            version,
          );
          continue;
        }
        throw mismatchError(version, null, expected);
      }
      // A version this build does not know is left alone (a newer build ran here); a known
      // version must carry the same name.
      if (expected !== undefined && row.name !== expected) {
        throw mismatchError(version, row.name, expected);
      }
    }
  });
}

/** Return the set of already-applied migration versions. */
function appliedVersions(db: Database): Set<number> {
  const rows = db.prepare('SELECT version FROM schema_migrations').all();
  return new Set(rows.map((r) => Number(r.version)));
}

/**
 * Apply all pending migrations in order, each inside its own transaction, recording the applied
 * version and name in `schema_migrations`. Idempotent: a re-boot against an up-to-date DB is a
 * no-op. Throws when an applied migration's recorded name differs from the code's (see
 * `reconcileApplied`). Returns the list of versions applied during this call.
 */
export function runMigrations(db: Database, clock: Clock): number[] {
  ensureMigrationsTable(db);
  reconcileApplied(db);
  const applied = appliedVersions(db);
  const insert = db.prepare(
    'INSERT INTO schema_migrations (version, applied_at, name) VALUES (?, ?, ?)',
  );
  const pending = MIGRATIONS.filter((m) => !applied.has(m.version)).sort(
    (a, b) => a.version - b.version,
  );

  const ranVersions: number[] = [];
  for (const migration of pending) {
    transaction(db, () => {
      db.exec(migration.sql);
      insert.run(migration.version, clock(), migration.name);
    });
    ranVersions.push(migration.version);
  }
  return ranVersions;
}
