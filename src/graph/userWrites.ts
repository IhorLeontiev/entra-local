import { isValueOfType } from '../config/customAttributes.js';
import type { Config } from '../config/schema.js';
import { isUniqueViolation, isValidEmail, parseExtensionName } from '../identity/userFlows.js';
import { passwordPolicyProblem } from '../identity/selfService.js';
import { transaction } from '../store/db.js';
import type { Store } from '../store/store.js';
import type { CustomAttributeValue, SignInType, User, UserIdentity } from '../store/types.js';
import { GraphMessages } from './errors.js';

/**
 * Pure logic of the Graph user writes (`POST/PATCH/DELETE /users`, `revokeSignInSessions`,
 * `deletedItems`): body parsing and validation, uniqueness checks and the store mutations. No
 * Fastify here; the routes in `writes.ts` map a {@link WriteFailure} onto a Graph error.
 */

export interface WriteFailure {
  status: number;
  code: string;
  message: string;
}

export type WriteResult<T> = { ok: true; value: T } | { ok: false; failure: WriteFailure };

function ok<T>(value: T): WriteResult<T> {
  return { ok: true, value };
}

function fail<T = never>(status: number, code: string, message: string): WriteResult<T> {
  return { ok: false, failure: { status, code, message } };
}

/** A `400 Request_BadRequest`, the code Graph uses for body validation problems. */
function badRequest<T = never>(message: string): WriteResult<T> {
  return fail(400, 'Request_BadRequest', message);
}

type DirectoryConfig = Pick<Config, 'tenantId' | 'directory'>;

type JsonObject = Record<string, unknown>;

function isObject(value: unknown): value is JsonObject {
  return value !== null && typeof value === 'object' && !Array.isArray(value);
}

/** `null` clears an extension on PATCH (and is ignored on POST). */
export type ExtensionValues = Record<string, CustomAttributeValue | null>;

const EXTENSION_PREFIX = 'extension_';

/**
 * Parse the `extension_<appId>_<Name>` properties of a request body into declared attribute values
 * (keyed by the declared short name). An undeclared name, or one under a foreign app id, is an
 * unknown property; a value of the wrong JSON type is invalid (no coercion from strings).
 */
export function parseExtensionProperties(
  config: Pick<Config, 'directory'>,
  body: JsonObject,
): WriteResult<ExtensionValues> {
  const out: ExtensionValues = {};
  for (const [key, value] of Object.entries(body)) {
    if (!key.toLowerCase().startsWith(EXTENSION_PREFIX)) continue;
    const name = parseExtensionName(config, key);
    const declared = name === undefined ? undefined : declaredType(config, name);
    if (name === undefined || declared === undefined) {
      return badRequest(GraphMessages.unknownProperty(key));
    }
    if (value === null) {
      out[name] = null;
    } else if (isValueOfType(declared, value)) {
      out[name] = value as CustomAttributeValue;
    } else {
      return badRequest(GraphMessages.invalidValue(key));
    }
  }
  return ok(out);
}

function declaredType(config: Pick<Config, 'directory'>, name: string) {
  return config.directory?.customAttributes.find((c) => c.name === name)?.dataType;
}

/** `@odata.type`, when present, must name the user type (`#` optional, any case). */
function checkOdataType(body: JsonObject): WriteFailure | undefined {
  const type = body['@odata.type'];
  if (type === undefined) return undefined;
  if (typeof type === 'string' && /^#?microsoft\.graph\.user$/i.test(type)) return undefined;
  return {
    status: 400,
    code: 'Request_BadRequest',
    message: GraphMessages.invalidValue('@odata.type'),
  };
}

/** Read an optional `string | null` property: `undefined` when absent, a failure for other types. */
function optionalString(body: JsonObject, key: string): WriteResult<string | null | undefined> {
  const value = body[key];
  if (value === undefined || value === null) return ok(value);
  if (typeof value !== 'string') return badRequest(GraphMessages.invalidValue(key));
  return ok(value);
}

/**
 * The `passwordProfile` password: `undefined` without a profile (or with `null`), the plaintext
 * when it satisfies the policy. `forceChangePasswordNextSignIn(WithMfa)` are type-checked and
 * ignored; a profile without a password is a missing value.
 */
function parsePasswordProfile(body: JsonObject): WriteResult<string | undefined> {
  const profile = body['passwordProfile'];
  if (profile === undefined || profile === null) return ok(undefined);
  if (!isObject(profile)) return badRequest(GraphMessages.invalidValue('passwordProfile'));
  for (const flag of ['forceChangePasswordNextSignIn', 'forceChangePasswordNextSignInWithMfa']) {
    const v = profile[flag];
    if (v !== undefined && v !== null && typeof v !== 'boolean') {
      return badRequest(GraphMessages.invalidValue(flag));
    }
  }
  const password = profile['password'];
  if (password === undefined || password === null || password === '') {
    return badRequest(GraphMessages.requiredValue('passwordProfile'));
  }
  if (typeof password !== 'string')
    return badRequest(GraphMessages.invalidValue('passwordProfile'));
  if (passwordPolicyProblem(password) !== null) {
    return badRequest(GraphMessages.passwordComplexity);
  }
  return ok(password);
}

/** `passwordPolicies` is a string that is accepted and ignored. */
function checkPasswordPolicies(body: JsonObject): WriteFailure | undefined {
  const v = body['passwordPolicies'];
  if (v === undefined || v === null || typeof v === 'string') return undefined;
  return {
    status: 400,
    code: 'Request_BadRequest',
    message: GraphMessages.invalidValue('passwordPolicies'),
  };
}

const SIGN_IN_TYPES: readonly SignInType[] = ['emailAddress', 'userName'];

function parseIdentities(value: unknown): WriteResult<UserIdentity[]> {
  if (value === undefined || value === null) return ok([]);
  const invalid = (): WriteResult<UserIdentity[]> =>
    badRequest(GraphMessages.invalidValue('identities'));
  if (!Array.isArray(value)) return invalid();
  const out: UserIdentity[] = [];
  for (const item of value as unknown[]) {
    if (!isObject(item)) return invalid();
    const { signInType, issuer, issuerAssignedId } = item;
    if (
      typeof signInType !== 'string' ||
      !(SIGN_IN_TYPES as readonly string[]).includes(signInType)
    ) {
      return invalid();
    }
    if (typeof issuer !== 'string' || issuer === '') return invalid();
    if (typeof issuerAssignedId !== 'string' || issuerAssignedId.trim() === '') return invalid();
    if (signInType === 'emailAddress') {
      const email = issuerAssignedId.trim().toLowerCase();
      if (!isValidEmail(email)) return invalid();
      out.push({ signInType: 'emailAddress', issuer, issuerAssignedId: email });
    } else {
      out.push({ signInType: 'userName', issuer, issuerAssignedId: issuerAssignedId.trim() });
    }
  }
  return ok(out);
}

/** Validated input of `POST /users`. */
export interface UserCreateInput {
  userPrincipalName: string;
  displayName: string;
  givenName: string | null;
  surname: string | null;
  mail: string | null;
  accountEnabled: boolean;
  /** Plaintext password; `null` creates a password-less account. */
  password: string | null;
  identities: UserIdentity[];
  customAttributes: Record<string, CustomAttributeValue>;
}

/** Parse and validate a `POST /users` body. Properties the emulator does not store are ignored. */
export function parseUserCreate(
  config: Pick<Config, 'directory'>,
  body: unknown,
): WriteResult<UserCreateInput> {
  if (!isObject(body)) return badRequest(GraphMessages.emptyPayload);
  const typeFailure = checkOdataType(body);
  if (typeFailure) return { ok: false, failure: typeFailure };

  const displayName = body['displayName'];
  if (displayName === undefined || displayName === null || displayName === '') {
    return badRequest(GraphMessages.requiredValue('displayName'));
  }
  if (typeof displayName !== 'string') return badRequest(GraphMessages.invalidValue('displayName'));

  const accountEnabled = body['accountEnabled'] ?? true;
  if (typeof accountEnabled !== 'boolean') {
    return badRequest(GraphMessages.invalidValue('accountEnabled'));
  }

  const givenName = optionalString(body, 'givenName');
  if (!givenName.ok) return givenName;
  const surname = optionalString(body, 'surname');
  if (!surname.ok) return surname;
  const mail = optionalString(body, 'mail');
  if (!mail.ok) return mail;

  const identities = parseIdentities(body['identities']);
  if (!identities.ok) return identities;

  const upn = body['userPrincipalName'];
  if (upn !== undefined && upn !== null && typeof upn !== 'string') {
    return badRequest(GraphMessages.invalidValue('userPrincipalName'));
  }
  const userPrincipalName =
    (typeof upn === 'string' && upn.trim() !== '' ? upn.trim() : undefined) ??
    identities.value.find((i) => i.signInType === 'emailAddress')?.issuerAssignedId ??
    identities.value.find((i) => i.signInType === 'userName')?.issuerAssignedId;
  if (userPrincipalName === undefined) {
    return badRequest(GraphMessages.requiredValue('userPrincipalName'));
  }

  const policies = checkPasswordPolicies(body);
  if (policies) return { ok: false, failure: policies };
  const password = parsePasswordProfile(body);
  if (!password.ok) return password;

  const extensions = parseExtensionProperties(config, body);
  if (!extensions.ok) return extensions;
  const customAttributes: Record<string, CustomAttributeValue> = {};
  for (const [name, value] of Object.entries(extensions.value)) {
    if (value !== null) customAttributes[name] = value;
  }

  return ok({
    userPrincipalName,
    displayName,
    givenName: givenName.value ?? null,
    surname: surname.value ?? null,
    mail: mail.value === undefined || mail.value === null || mail.value === '' ? null : mail.value,
    accountEnabled,
    password: password.value ?? null,
    identities: identities.value,
    customAttributes,
  });
}

/** Validated input of `PATCH /users/{id}`; absent fields are left unchanged. */
export interface UserPatchInput {
  accountEnabled?: boolean;
  displayName?: string;
  givenName?: string | null;
  surname?: string | null;
  mail?: string | null;
  password?: string;
  /** Declared attribute values to merge; `null` removes the attribute. */
  extensions: ExtensionValues;
}

/** Parse and validate a `PATCH /users/{id}` body. Properties the emulator does not store are ignored. */
export function parseUserPatch(
  config: Pick<Config, 'directory'>,
  body: unknown,
): WriteResult<UserPatchInput> {
  if (!isObject(body)) return badRequest(GraphMessages.emptyPayload);
  const typeFailure = checkOdataType(body);
  if (typeFailure) return { ok: false, failure: typeFailure };

  const patch: UserPatchInput = { extensions: {} };

  if ('accountEnabled' in body) {
    if (typeof body['accountEnabled'] !== 'boolean') {
      return badRequest(GraphMessages.invalidValue('accountEnabled'));
    }
    patch.accountEnabled = body['accountEnabled'];
  }
  if ('displayName' in body) {
    const v = body['displayName'];
    if (v === null || v === '') return badRequest(GraphMessages.requiredValue('displayName'));
    if (typeof v !== 'string') return badRequest(GraphMessages.invalidValue('displayName'));
    patch.displayName = v;
  }
  for (const key of ['givenName', 'surname', 'mail'] as const) {
    if (!(key in body)) continue;
    const v = optionalString(body, key);
    if (!v.ok) return v;
    patch[key] = key === 'mail' && v.value === '' ? null : (v.value ?? null);
  }

  const policies = checkPasswordPolicies(body);
  if (policies) return { ok: false, failure: policies };
  const password = parsePasswordProfile(body);
  if (!password.ok) return password;
  if (password.value !== undefined) patch.password = password.value;

  const extensions = parseExtensionProperties(config, body);
  if (!extensions.ok) return extensions;
  patch.extensions = extensions.value;
  return ok(patch);
}

/** Resolve a user by object id, else by user principal name. */
export function findGraphUser(store: Store, idOrUpn: string): User | undefined {
  return store.users.getById(idOrUpn) ?? store.users.getByUpn(idOrUpn);
}

const conflict = (
  property: 'userPrincipalName' | 'identities' | 'proxyAddresses',
): WriteResult<never> => badRequest(GraphMessages.conflict(property));

/**
 * Create a user (and its identities) atomically. Uniqueness is checked up front, in order:
 * identity values, duplicates within the body, the UPN, then `mail`. A UNIQUE violation in the
 * transaction (a concurrent writer) is reported as an identity conflict. Stricter than Entra:
 * identity values are unique across issuers, as in the seed.
 */
export function createGraphUser(
  store: Store,
  config: DirectoryConfig,
  input: UserCreateInput,
): WriteResult<User> {
  const seen = new Set<string>();
  for (const identity of input.identities) {
    const key = identity.issuerAssignedId.toLowerCase();
    if (store.users.findBySignInName(identity.issuerAssignedId) || seen.has(key)) {
      return conflict('identities');
    }
    seen.add(key);
  }
  if (store.users.findBySignInName(input.userPrincipalName)) return conflict('userPrincipalName');
  if (input.mail !== null && store.users.findByEmail(input.mail)) return conflict('proxyAddresses');

  try {
    const user = transaction(store.db, () => {
      const created = store.users.create({
        tenantId: config.tenantId,
        userPrincipalName: input.userPrincipalName,
        displayName: input.displayName,
        givenName: input.givenName,
        surname: input.surname,
        mail: input.mail,
        accountEnabled: input.accountEnabled,
        customAttributes: input.customAttributes,
        ...(input.password !== null ? { password: input.password } : {}),
      });
      store.users.replaceIdentities(created.id, input.identities);
      return created;
    });
    return ok(user);
  } catch (err) {
    if (isUniqueViolation(err)) return conflict('identities');
    throw err;
  }
}

/** Apply a validated patch to `user`. A `mail` held by another user is a `proxyAddresses` conflict. */
export function updateGraphUser(
  store: Store,
  user: User,
  patch: UserPatchInput,
): WriteResult<User> {
  if (patch.mail !== undefined && patch.mail !== null) {
    const holder = store.users.findByEmail(patch.mail);
    if (holder && holder.id !== user.id) return conflict('proxyAddresses');
  }
  const extensionNames = Object.keys(patch.extensions);
  let customAttributes: Record<string, CustomAttributeValue> | undefined;
  if (extensionNames.length > 0) {
    customAttributes = { ...user.customAttributes };
    for (const name of extensionNames) {
      const value = patch.extensions[name];
      if (value === null || value === undefined) delete customAttributes[name];
      else customAttributes[name] = value;
    }
  }
  try {
    const updated = store.users.update(user.id, {
      ...(patch.accountEnabled !== undefined ? { accountEnabled: patch.accountEnabled } : {}),
      ...(patch.displayName !== undefined ? { displayName: patch.displayName } : {}),
      ...(patch.givenName !== undefined ? { givenName: patch.givenName } : {}),
      ...(patch.surname !== undefined ? { surname: patch.surname } : {}),
      ...(patch.mail !== undefined ? { mail: patch.mail } : {}),
      ...(patch.password !== undefined ? { password: patch.password } : {}),
      ...(customAttributes !== undefined ? { customAttributes } : {}),
    });
    return ok(updated ?? user);
  } catch (err) {
    if (isUniqueViolation(err)) return conflict('proxyAddresses');
    throw err;
  }
}

/**
 * Delete a user with its grants and record it in `deleted_items`, in one transaction. A hard
 * delete: the sign-in names are free again at once (a known difference from Entra's soft delete).
 */
export function deleteGraphUser(store: Store, user: User): void {
  transaction(store.db, () => {
    store.deleteUserCascade(user.id);
    store.deletedItems.record(user.id, 'user');
  });
}

/** Permanently delete a deleted item. `false` when `id` is not in the deleted items. */
export function purgeDeletedItem(store: Store, id: string): boolean {
  return store.deletedItems.remove(id);
}

/** Revoke every refresh token and SSO session of a user; issued access tokens live until expiry. */
export function revokeUserSessions(store: Store, userId: string): void {
  transaction(store.db, () => {
    store.refreshTokens.revokeAllForUser(userId);
    store.sessions.deleteForUser(userId);
  });
}
