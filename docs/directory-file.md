# Declarative directory file (`SEED_FILE`)

Describe your own directory in one JSON file and Entra Local applies it on every start: tenant, users,
groups and app registrations with **fixed ids**, scopes, app roles, secrets, redirect URIs and optional
claims. The admin API generates `appId`s, so this file is the way to get a reproducible directory.

> **Security warning.** The file holds **plaintext dev credentials** (user `password`, app secret `value`).
> Put development values in it only and never reuse a real password or secret. Treat the file as
> non-secret test data: it is meant to be committed next to the project that uses the emulator.

Without `SEED_FILE` nothing changes: the built-in demo directory is seeded as before.

## Enabling it

| Setting     | Value                             |
| ----------- | --------------------------------- |
| Env         | `SEED_FILE=./directory.json`      |
| Config file | `"seedFile": "./directory.json"`  |

The path is resolved against the working directory (like `CONFIG_FILE`). In Docker, mount the file and point
the variable at the container path:

```bash
docker run -p 8443:8443 -v entra-local-data:/app/data \
  -v ./directory.json:/app/seed/directory.json:ro \
  -e SEED_FILE=/app/seed/directory.json \
  ghcr.io/cmaneu/entra-local
```

A complete example is in [`entra-local.directory.example.json`](../entra-local.directory.example.json).
Add `"$schema": "./schemas/directory.v1.schema.json"` for editor completion and validation; the schema is
[`schemas/directory.v1.schema.json`](../schemas/directory.v1.schema.json).

## Format (`version: 1`)

Unknown properties are errors at every level. Ids are GUIDs (stored lower-case).

```jsonc
{
  "$schema": "./schemas/directory.v1.schema.json",
  "version": 1,
  "includeBuiltInSeed": false, // default false
  "tenant": { "id": "…", "displayName": "…" }, // both optional
  "users": [
    {
      "id": "…",
      "userPrincipalName": "ada@example.dev",
      "mail": "ada@example.dev",
      "displayName": "Ada Lovelace",
      "givenName": "Ada",
      "surname": "Lovelace",
      "password": "Password1!",
      "accountEnabled": true,
    },
  ],
  "groups": [{ "id": "…", "displayName": "Operators", "description": "…", "members": ["<user id>"] }],
  "apps": [
    {
      "appId": "…",
      "displayName": "Example API",
      "isConfidential": false,
      "appIdUri": "api://example-api",
      "secrets": [
        { "id": "…", "displayName": "dev secret", "value": "…", "expiresAt": "2030-01-01T00:00:00Z" },
      ],
      "redirectUris": [{ "uri": "myapp://auth", "type": "native" }], // spa | web | native
      "scopes": [
        { "id": "…", "value": "access_as_user", "adminConsentDisplayName": "…", "isEnabled": true },
      ],
      "appRoles": [
        {
          "id": "…",
          "value": "Jobs.Run",
          "displayName": "…",
          "allowedMemberTypes": ["Application"],
          "isEnabled": true,
        },
      ],
      "optionalClaims": { "idToken": [], "accessToken": [{ "name": "email" }] },
      "groupMembershipClaims": "None",
      "groupOverageLimit": 200,
      "requestedAccessTokenVersion": 2,
    },
  ],
}
```

Field names match the admin API and the token-configuration manifest shape
(see [token-configuration.md](token-configuration.md)).

- `tenant.id` is optional. If `TENANT_ID` / config `tenantId` are unset, it **supplies the tenant id**, so a
  consumer needs only one copy. If both are set and differ, start-up fails.
- `redirectUris[].uri` may use custom schemes (`myapp://auth`). Redirect URIs match exactly.
- `scopes` require the app to have an `appIdUri`.
- `requestedAccessTokenVersion` accepts only `2` (the emulator issues v2 tokens); it is not stored.
- `secrets[].id`, `scopes[].id` and `appRoles[].id` are optional. When omitted they are derived
  deterministically: the first 16 bytes of SHA-256 of `<appId>:scope:<value>`, `<appId>:role:<value>` or
  `<appId>:secret:<displayName>`, formatted as a GUID. Secret ids never depend on the secret value.
- Unsupported optional claim names are accepted and logged as warnings (stored, never emitted).

### Validation

Checked while loading the configuration; a failure stops start-up with the JSON path of every problem
(for example `SEED_FILE:apps[0].scopes[1].value: duplicate scope value 'x'`). Enforced: unique user ids,
user principal names (case-insensitive), group ids, app ids, `appIdUri`s, per-app scope values, role
values, secret display names and redirect URIs, and explicit child ids across all apps; group members must be users in the file; `appIdUri` is
required when scopes are declared.

## Semantics

On every start (unless `SEED_ON_START=false`):

1. The built-in demo seed runs only on an **empty database** and only if there is no file or the file sets
   `includeBuiltInSeed: true`.
2. The file is applied in one transaction. It is authoritative for what it declares, **including child
   collections**: redirect URIs, scopes, app roles, secrets and group members of a declared entity are made
   equal to the file. Anything added to a declared app or group in the portal is removed on the next apply.
3. An omitted `password` or secret `value` keeps the stored credential; a present one overwrites it
   (a password you reset in the portal for a file user that declares a `password` reverts on restart).

The admin routes `POST /admin/api/reset` (with `reseed`) and `POST /admin/api/seed`, and `store.reset()`,
re-apply the built-in seed (when allowed) and the file. With a file configured, the seed route always
re-applies it.

### Removal, adoption, conflicts

Entra Local records which users, groups and apps it applied from the file (table `directory_applied`).

- **Removed from the file: pruned.** Entities applied earlier and no longer declared are deleted with
  their dependents (tokens, codes, sessions, memberships, app children).
- **Never applied from the file: never pruned.** Users who signed up, and entities created in the portal,
  stay.
- **Adoption.** An existing row that was not applied from the file but has a declared id is updated to the
  file's values and tracked from then on.
- **Replacement.** A declared user or app that matches a row not applied from the file only on the natural key
  (user principal name, case-insensitive; app `appIdUri`) but has a different id **replaces** that row: it is
  deleted with its dependents (tokens, codes, sessions, memberships, app children) and the declared entity is
  created. This is how a signed-up or portal-made user is turned into the file's user. One info line per
  replacement is logged (kind, key, old and new id). Ids are token `oid`/`aud` values, so tokens of the
  replaced row stop validating against the directory.
- **Adopted rows are pruned later.** Adoption (same id) and replacement make the row a tracked file entity, so it is
  deleted when it later leaves the file, even if it was originally created in the portal or by the built-in seed.
- **Conflicts.** Only two cases remain: an explicit scope, app role or secret `id` already held by another app
  in the database (child ids are global), and a tenant mismatch. Start-up fails (exit code 1) and the admin
  seed/reset routes answer `409`, naming the row and the fix. Seed and reset with a file are atomic, so a
  `409` leaves the database unchanged.
- **Tenant.** A database that already belongs to a different tenant than the configured one fails start-up. The configured spelling is kept as written; a persisted tenant id that differs only in case also fails start-up (set `TENANT_ID` to the persisted spelling).

## Notes for contributors

The tracking table is migration `003`. Upstream PR #37 also adds a `migration-003`; whichever merges second
must renumber (see `specs/2026-12-05_29-directory-seed-file.md`).
