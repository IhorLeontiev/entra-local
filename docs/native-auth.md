# Native authentication

Microsoft Entra External ID *native authentication* lets an app render its own sign-in UI and call the
identity service directly (`initiate`, `challenge`, `token`) instead of redirecting the browser. Entra
Local emulates sign-in, sign-up and password reset through it, so you can develop and test such a client
locally.

It is **off by default**: with the flag off nothing changes for existing clients.

> **Warning: development only.** Entra Local never sends e-mail. One-time codes are written to the log
> and to an unauthenticated outbox at `/admin/api/outbox`, so anyone who can reach the port can read
> them. Keep the port on `localhost` or an isolated container.

## Enable it

| Environment variable | Config file key | Default |
|---|---|---|
| `NATIVE_AUTH` | `nativeAuth` | `false` |

```bash
NATIVE_AUTH=true pnpm start
```

Sign-up and password reset need their own settings as well (they only change what `start` answers; with
the setting off the call answers `{ "challenge_type": "redirect" }`):

| Flow | Needs |
|---|---|
| Sign-up | `NATIVE_AUTH` and `SELF_SERVICE_SIGNUP` |
| Password reset | `NATIVE_AUTH`, `PASSWORD_RESET` and `REQUIRE_PASSWORD` |

With `REQUIRE_PASSWORD` on, sign-up also collects a password (`credential_required`); with it off the new
account has no password unless one was given at `start`, and signs in with a code.

## Configure the client

- **Authority:** `https://localhost:<port>/<tenantId>` (or `http://` with `TLS_ENABLED=false`). The
  endpoints are `POST <authority>/oauth2/v2.0/initiate`, `/challenge` and `/token`.
- **Application:** any registered **public** client (a confidential client is refused). Give it the
  scopes you request, for example `openid profile offline_access api://<api-app-id>/<scope>`.
- **`challenge_type`:** the list you send to `initiate` and `challenge` must include `redirect`
  (`password oob redirect` is the usual value), otherwise the call fails with `invalid_request`.
- **Users:** a user with a password signs in with the password; a user without a password gets a code
  sent to their e-mail address (`mail`, else an e-mail identity, else a user principal name containing
  `@`). The user name can be the user principal name, a sign-in identity (see the
  [directory file](directory-file.md)) or the e-mail address, in any case.

## The flow

1. `initiate` with `client_id`, `username`, `challenge_type`. Answers `{ "continuation_token": "..." }`,
   or `{ "challenge_type": "redirect" }` when the account cannot use any method the client offered.
2. `challenge` with `client_id`, `continuation_token`, `challenge_type`. For a password user it answers
   `{ "challenge_type": "password", "continuation_token": "..." }`. For a code user it sends an 8-digit
   code and answers `{ "challenge_type": "oob", "continuation_token", "challenge_target_label",
   "code_length", "interval", ... }`. Calling it again with the newest token sends a new code.
3. `token` with `client_id`, `continuation_token`, `grant_type=password` and `password`, or
   `grant_type=oob` and `oob`, plus `scope`. Answers the same token response as the hosted flow;
   `refresh_token` is included only when the scope has `offline_access`. Redeem it with the normal
   `refresh_token` grant.

A continuation token stays valid for 15 minutes and can be reused, so a client may retry the same token
after a wrong password or code. Tokens stop working when the emulator restarts.

## Sign-up

Endpoints: `POST <authority>/signup/v1.0/start`, `/challenge` and `/continue`. All take `client_id`; the
`challenge_type` list must include `redirect`.

1. `start` with `username` (the e-mail address) and `challenge_type`, optionally `password` and `attributes`.
   Answers `{ "continuation_token" }`. An address that is already a user or a sign-in identity is
   `user_already_exists`; the address must look like `name@domain.tld`.
2. `challenge` with the token and `challenge_type`: sends an 8-digit code and answers the `oob` body (as for
   sign-in). Calling it again sends a new code.
3. `continue` with `grant_type=oob` and `oob`. The answer is the next need, as an error that carries a fresh
   `continuation_token` to continue with:
   - `credential_required`: send `grant_type=password` and `password` to `continue` with that token (you may
     also call `challenge` first; it answers `{ "challenge_type": "password" }`).
   - `attributes_required`: with `required_attributes` (`[{ "name", "type", "required": true }]`); send
     `grant_type=attributes` and `attributes`.
   - Otherwise `{ "continuation_token" }`: the account exists.
4. `token` with `grant_type=continuation_token`, `continuation_token` and `scope` signs the new user in.

**Attributes.** They come from the [user flow](directory-file.md) of the calling app; an app in no flow
collects `givenName` and `surname` (display name "given surname"). `attributes` is a JSON object in a string:
built-in attributes by name, custom attributes by wire name `extension_<extensionAppId without
dashes>_<Name>`. Values may be strings: booleans as `"true"` / `"false"`, int64 as `"42"`. An unknown or
wrong-typed attribute is `attribute_validation_failed` with `invalid_attributes: [{ "name" }]`; retry with the
token in the error (at `start` there is no token). A boolean that is not `true` counts as missing.

An early `password` or `attributes` at `start` is validated at once and kept, so the code can finish the
sign-up. The password is never stored in the token, only its scrypt hash.

## Password reset

Endpoints: `POST <authority>/resetpassword/v1.0/start`, `/challenge`, `/continue`, `/submit` and
`/poll_completion`.

1. `start` with `username` (user principal name, sign-in identity or e-mail) and `challenge_type`. An unknown
   or disabled account is `user_not_found`.
2. `challenge` with the token and `challenge_type`: sends the code and answers the `oob` body. Calling it again
   sends a new code.
3. `continue` with `grant_type=oob` and `oob` answers `{ "continuation_token" }`.
4. `submit` with the token and `new_password` (at least 8 characters) answers `{ "continuation_token",
   "poll_interval": 1 }`. The password is applied at once; an account without a password gets one.
5. `poll_completion` with the token answers `{ "status": "succeeded", "continuation_token" }`.
6. `token` with `grant_type=continuation_token` and that token signs the user in.

Codes sent by sign-up and reset appear in the log and the outbox with `requestType` `signUp` /
`passwordReset` and `surface: "native"`.

## Reading codes

- **Log:** `[simulated e-mail] verification code for <address>: <code> (signIn, client <clientId>)` (the
  request type is `signIn`, `signUp` or `passwordReset`).
- **Outbox:** `GET /admin/api/outbox?to=<address>` answers `{ "value": [ { "id", "createdAt",
  "requestType", "channel", "to", "code", "clientId", "surface" } ] }`, newest first, the last 100,
  in memory only. `to` is a case-insensitive exact match. Hosted sign-up and password reset codes appear
  there too (`surface: "hosted"`).

## Errors

Errors are HTTP 400 (an unknown tenant is the exception: its body has only `error` and
`error_description`) with `error`, `error_description`, `error_codes`, `timestamp`, `trace_id`,
`correlation_id` (the request's `client-request-id`) and, for a wrong code, `suberror`.

| Situation | `error` | `error_codes` | Notes |
|---|---|---|---|
| Missing parameter, or no `redirect` in `challenge_type` | `invalid_request` | 900144 | |
| Unknown client | `invalid_client` | 700016 | |
| Confidential client | `unauthorized_client` | 700016 | |
| Unknown user | `user_not_found` | 50034 | no continuation token |
| Bad, tampered or other-client token | `invalid_grant` | 50013 | |
| Expired token | `expired_token` | 70020 | |
| Token used at the wrong step | `invalid_grant` | 90100 | |
| Wrong password | `invalid_grant` | 50126 | the token can be retried |
| Address already taken (sign-up) | `user_already_exists` | 1003037 | also for a replayed final step |
| Invalid address (sign-up) | `invalid_request` | 90100 | |
| Password required (sign-up) | `credential_required` | 55103 | carries `continuation_token` |
| Attributes required (sign-up) | `attributes_required` | 55106 | carries `continuation_token` and `required_attributes` |
| Invalid attributes | `invalid_grant` | 55107 | `suberror: attribute_validation_failed`, `invalid_attributes`, `continuation_token` (none at `start`) |
| `attributes` not a JSON object | `invalid_request` | 900144 | |
| Password shorter than 8 characters | `invalid_grant` | 399246 | `suberror: password_too_short` |
| Grant not supported by `continue` | `unsupported_grant_type` | 70003 | |
| Wrong code | `invalid_grant` | 50181 | `suberror: invalid_oob_value` |
| Disabled account | `invalid_grant` | 50057 | checked after the credential |
| Invalid scope | `invalid_scope` | 70011 | |
| Unknown tenant | `invalid_request` | none | body is only `error` and `error_description` |

Some codes and texts are provisional guesses at Entra's behaviour; see the
[spec](../specs/2026-12-05_36-native-auth.md).

## Differences from Entra External ID

- No rate limits or attempt caps on passwords or codes.
- Continuation tokens are not single-use and do not survive a restart.
- The account decides the method (a password user never falls back to a code); the client's list only
  limits what may be offered.
- Sign-in ignores `REQUIRE_PASSWORD`: a password is checked whenever the account has one. Sign-up asks for
  a password only when it is on.
- Only `password_too_short` is reported for a password (the one rule is "at least 8 characters"), never
  `password_too_weak`.
- The final steps of sign-up and reset can be replayed until their token expires (a replayed sign-up is
  `user_already_exists`; a replayed `submit` applies the password again).
- Hosted sign-up does not collect the user flow's attributes or create identities; native sign-up does.
- `required_attributes` has no `options.regex`; `username` on the `continuation_token` grant is ignored.
- A password reset is applied at `submit`, and `poll_completion` is immediately `succeeded`.

Spec: [`specs/2026-12-05_36-native-auth.md`](../specs/2026-12-05_36-native-auth.md).
