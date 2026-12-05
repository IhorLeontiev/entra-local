# Self-service sign-up

Microsoft Entra External ID lets people create their own account while signing in. Entra Local can
emulate that journey so you can test first-sign-in provisioning and e-mail claiming locally.

It is **off by default**: with the flag off the sign-in page and behaviour are exactly what they were
before, and `prompt=create` is ignored.

> Entra Local **never sends e-mail**. The verification code is shown on the page in a panel labelled
> "Simulated e-mail — Entra Local does not send e-mail" and is logged at `info` level. Self-service
> sign-up therefore proves nothing about e-mail ownership. Keep the port on `localhost` or an isolated
> container.

## Enable it

| Environment variable | Config file key | Default |
|---|---|---|
| `SELF_SERVICE_SIGNUP` | `selfServiceSignUp` | `false` |

```bash
SELF_SERVICE_SIGNUP=true pnpm start
# Docker
docker run -p 8443:8443 -e SELF_SERVICE_SIGNUP=true ghcr.io/cmaneu/entra-local
```

It works with both sign-in modes: the passwordless account picker (default) and the password form
(`REQUIRE_PASSWORD=true`). In password mode the sign-up asks for a password and a confirmation; in
picker mode the created account has no password.

## The journey

1. **Entry.** Either your app sends `prompt=create` (MSAL: `loginRedirect({ scopes, prompt: 'create' })`)
   — which goes straight to sign-up and skips single sign-on — or the user selects **Create one** under
   "No account?" on the account picker or password form. A `login_hint` pre-fills the e-mail.
2. **E-mail.** The address is checked against existing users' user principal name **and** `mail`,
   case-insensitively. If it exists the page says "An account with this email address already exists." and
   offers **Sign in instead**, which returns to sign-in with the matched account's stored user principal name as the
   hint (password sign-in matches the UPN exactly, so `Alice@Contoso.com` is hinted as stored).
3. **Verify your email.** A random 6-digit code is generated. It is shown in the simulated e-mail panel
   (`data-testid="el-simulated-code"` on the code element, handy for browser tests) and logged. It expires
   after 10 minutes; **Resend code** issues a new one. A wrong code asks you to resend.
4. **Profile.** Given name, surname and display name (default "given surname"), plus password and
   confirmation in password mode (at least 8 characters, must match). The verified e-mail cannot be changed.
5. **Done.** The user is created (random object id; user principal name and `mail` are the lower-cased
   e-mail) and the original authorize request completes as a normal sign-in: SSO session, authorization
   code to your redirect URI, tokens from `/token`.

The whole attempt must finish within 15 minutes.

## How it is protected

Each step is a `POST` to `/authorize` carrying the original signed `__el_state` and a second signed state
`__el_ss` (flow, e-mail, expiry, a hash that binds the code to the flow and e-mail, step marker). The step marker only becomes
`verified` when the correct code is entered, so a state from the e-mail step cannot be replayed at the
profile step. The client and redirect URI are re-checked at every step, duplicates are re-checked right
before the user is created, and every echoed value is HTML-escaped. The code itself is shown on the page by design, so the hash is
not a secrecy measure, and `__el_ss` is not single-use or bound to the browser session (accepted for a
development tool).

The device-code approval pages offer neither sign-up nor password reset.

Spec: [`specs/2026-12-05_30-self-service-signup.md`](../specs/2026-12-05_30-self-service-signup.md).
