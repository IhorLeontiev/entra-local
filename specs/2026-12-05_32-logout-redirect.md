# Feature #32 — Logout redirect (`LOGOUT_REDIRECT`)

- **Roadmap ref:** Compatibility follow-up to Iteration 1 feature [#9](2026-06-22_09-userinfo-logout.md)
  (UserInfo & Logout). Placeholder number (#29–#31 are reserved on other branches).
- **Dependencies:** #9 (logout endpoint), #1 (config).
- **Status:** ✅ Done (opt-in flag, default off).

---

## Goal / outcome

Real Entra answers `GET /{tenant}/oauth2/v2.0/logout?post_logout_redirect_uri=...` with a redirect back
to the application. Entra Local (#9) instead renders a signed-out page with a "Return to application"
link, which leaves `msal-browser` `logoutRedirect` stranded on the emulator. This feature adds an
opt-in flag so the emulator redirects like Entra does, without changing the default behaviour.

## Behaviour

- New config: env `LOGOUT_REDIRECT` / file key `logoutRedirect`, boolean, **default `false`**.
- **Flag off:** behaviour and HTML are byte-identical to #9.
- **Flag on:** the SSO session and cookie are cleared first, exactly as today. Then, when
  `post_logout_redirect_uri` is validated, the endpoint responds `302` to it (`Cache-Control: no-store`)
  with `state` appended when supplied. Validation:
  - the client is identified by the `client_id` param or, when absent, by the `aud` (then `azp`) of the
    `id_token_hint` (signature **not** verified, as in #9);
  - the URI must **exactly** match one of that client's registered redirect URIs;
  - the scheme must be `http` or `https`.
- Anything that does not validate keeps today's signed-out page (`200`, no link).
- There is **no** tenant-wide match: without `client_id` and without a resolvable `id_token_hint` the
  signed-out page is rendered.

## Acceptance criteria

1. With the flag off (default) a validated URI still renders the page with the return link (unchanged).
2. Flag on + `client_id` match → `302` to the URI with `state`; session row deleted, cookie expired.
3. Flag on + `id_token_hint` (`aud` or `azp`) match → `302`.
4. Flag on + unregistered URI, non-http(s) scheme, or no resolvable client → signed-out page; session
   still cleared.
5. Real `msal-browser` `logoutRedirect` lands on the app URL with the flag on (`test/e2e/userinfo-logout.e2e.ts`).

## Tests

`test/integration/userinfo-logout.test.ts` ("Logout redirect flag"), `test/unit/config.test.ts`
(default `false`), `test/e2e/userinfo-logout.e2e.ts`.
