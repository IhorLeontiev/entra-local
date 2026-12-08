# Multifactor authentication

Microsoft Entra External ID can require a second factor for customer sign-ins: an **e-mail one-time passcode**
or SMS, after the first factor (password). In a real external tenant an administrator enforces it per app
(Conditional Access). Entra Local emulates the e-mail passcode for the hosted sign-in pages and for
[native authentication](native-auth.md). It is **off by default**: with no `mfa` setting in the directory file,
nothing changes.

> **Warning: development only.** Codes are written to the log and to the unauthenticated outbox at
> `/admin/api/outbox` (`requestType: "signIn"`, `surface: "hosted"` or `"native"`), like every other code.

## Enable it

MFA is a setting of a [user flow](directory-file.md) in the directory file (`SEED_FILE`). It applies to the
apps listed in that flow (an app is in at most one flow):

```json
"userFlows": [
  {
    "displayName": "Sign up and sign in",
    "applications": ["<app id>"],
    "attributes": ["givenName", "surname"],
    "mfa": { "required": true, "methods": ["email"] }
  }
]
```

`required` defaults to `true`, `methods` to `["email"]` (the only supported value). A flow without `mfa`, an app in
no flow and `required: false` never challenge. This stands in for Conditional Access: external tenants enforce
MFA per app there, and the emulator has no policy objects.

The strong method of a user is the address codes are sent to: `mail`, else an e-mail identity, else a user
principal name containing `@` (the same rule as native sign-in codes). A user with no address cannot complete MFA.

## Hosted sign-in

After the password (or the account choice, when `REQUIRE_PASSWORD` is off) the `/authorize` POST answers a
"Verify your identity" page instead of issuing the code. The page shows the simulated e-mail (the code, in a
labelled panel), sends it through the shared delivery seam (log, outbox and the optional
[OnOtpSend callout](otp-send-callout.md)), and accepts the 6-digit code. A wrong code re-renders the page; an
expired code (10 minutes) is replaced by a new one; "Resend code" sends another. State travels in a signed
hidden field next to the usual signed authorize state, so the CSRF and tamper rules are unchanged. The SSO
session cookie is set only after the code is verified.

Tokens of an MFA sign-in carry the `amr` claim: `["pwd","mfa"]` (`["mfa"]` when there was no password step). It is
persisted on the authorization code (migration 1005), so the `authorization_code` redemption emits it in the ID
token and the access token. The emulator emits no `amr` for any other sign-in.

## Native authentication

See [native authentication](native-auth.md#multifactor-authentication) for the endpoints. In short: the client
sends `capabilities=mfa_required` to `initiate`; the `password` grant then answers `invalid_grant` /
`mfa_required`; `/introspect` lists the methods; `/challenge` (with the method `id`) sends the code;
`grant_type=mfa_oob` redeems it. Per the Learn pages, a client that omits the capability gets the `redirect`
challenge type.

## Not emulated and provisional

- **SMS** as a second factor, and **registering a strong method** (`registration_required`, `/register/v1.0/*`).
  A user with no e-mail address is sent to the web fallback (native `redirect`) or an error page (hosted).
- **Hosted SSO:** an existing session cookie signs the user in again without a challenge, even for an app that
  requires MFA (provisional: whether External ID re-challenges per app is not documented).
- **Sign-up** (hosted or native) does not challenge: the e-mail was just verified. A password reset does not
  either.
- **Refresh tokens:** the `amr` claim is not carried into tokens issued from a refresh token.
- The MFA code is sent as request type `signIn` through the delivery seam (and to the OnOtpSend callout).
- No attempt cap on codes. The native error code `50076` and the texts of the new errors are guesses.
- Not emulated: authentication-context-driven MFA, fraud protection blocking SMS, "remember this device".

## With other sign-in features

- **Order (native):** a federated-only account gets `redirect` first, then the sign-in method is chosen
  (`password` or, in an `emailOtp` flow, `oob`), and MFA follows the password only.
- **Order (hosted):** MFA applies to the account-picker or password sign-in. The email one-time-passcode
  sign-in (`signInMethod: emailOtp`) and a federated sign-in are not challenged; a federated code carries `idp`
  and no `amr`.
- **Claims:** the code keeps `auth_time` (the sign-in time, emitted with `max_age`), `idp` and `amr` together,
  so an MFA sign-in with `max_age` gets both `auth_time` and `amr: ["pwd", "mfa"]`.

## Learn references

- [Native authentication API reference](https://learn.microsoft.com/en-us/entra/identity-platform/reference-native-authentication-api):
  capabilities, `mfa_required`, `/introspect`, `/challenge` with `id`, `mfa_oob`, strong-method registration.
- [External ID MFA](https://learn.microsoft.com/en-us/entra/external-id/customers/how-to-multifactor-authentication-customers).
