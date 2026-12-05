# Native authentication (sign-in)

Microsoft Entra External ID *native authentication* lets an app render its own sign-in UI and call the
identity service directly (`initiate`, `challenge`, `token`) instead of redirecting the browser. Entra
Local can emulate the sign-in half of it, so you can develop and test such a client locally. Sign-up and
password reset through native authentication are not emulated yet.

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

## Reading codes

- **Log:** `[simulated e-mail] verification code for <address>: <code> (signIn, client <clientId>)`.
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
- `REQUIRE_PASSWORD` is ignored: a password is checked whenever the account has one.
- Sign-up, password reset and `grant_type=continuation_token` are not supported yet.

Spec: [`specs/2026-12-05_36-native-auth.md`](../specs/2026-12-05_36-native-auth.md).
