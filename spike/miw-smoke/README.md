# M.I.W. smoke spike

Proves `AddMicrosoftIdentityWebApi` validates tokens from the entra-local emulator (stock config, no TokenValidationParameters tweaks).

1. Export the dev cert: `dotnet dev-certs https --export-path <dir>/cert.pem --format Pem --no-password` (never commit it).
2. Start the emulator: `ORIGIN_MODE=compat TLS_ENABLED=true TLS_CERT=<dir>/cert.pem TLS_KEY=<dir>/cert.key pnpm start` (https://localhost:8443).
3. `cd Tests && dotnet test -p:MiwVersion=4.3.0` and again with `-p:MiwVersion=4.14.2`.

Env: `EMULATOR_URL` (default https://localhost:8443), `EMULATOR_INSECURE=1` to skip cert validation if the dev cert is not trusted.
Tests configure the emulator via the admin API (app role on the API app, `email` optional access-token claim).

## CIAM issuer variant (consumer stand-in check)

Start the emulator with a CIAM-shaped issuer and a password form:

```
T=11111111-1111-1111-1111-111111111111
ISSUER=https://$T.ciamlogin.com/$T/v2.0 ORIGIN_MODE=compat PUBLIC_ORIGIN=https://localhost:8443 REQUIRE_PASSWORD=true \
  TLS_ENABLED=true TLS_CERT=<dir>/cert.pem TLS_KEY=<dir>/cert.key pnpm start
```

- M.I.W.: `EXPECT_CIAM_ISSUER=1 dotnet test -p:MiwVersion=<4.3.0|4.14.2>` (adds a discovery/`iss`/JWKS issuer equality test).
- Browser: create user `spike@entralocal.dev` / `Spike-Test-1!` and an `All` scope on the API app via the admin API
  (`POST /admin/api/users`, `POST /admin/api/apps/<api>/scopes`), run the API (`ASPNETCORE_URLS=http://localhost:5100 dotnet run`),
  then `cd Browser && npm install && API_URL=http://localhost:5100 node e2e.mjs` (msal-browser 5, Playwright redirect sign-in + logoutRedirect).
