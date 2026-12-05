# M.I.W. smoke spike

Proves `AddMicrosoftIdentityWebApi` validates tokens from the entra-local emulator (stock config, no TokenValidationParameters tweaks).

1. Export the dev cert: `dotnet dev-certs https --export-path <dir>/cert.pem --format Pem --no-password` (never commit it).
2. Start the emulator: `ORIGIN_MODE=compat TLS_ENABLED=true TLS_CERT=<dir>/cert.pem TLS_KEY=<dir>/cert.key pnpm start` (https://localhost:8443).
3. `cd Tests && dotnet test -p:MiwVersion=4.3.0` and again with `-p:MiwVersion=4.14.2`.

Env: `EMULATOR_URL` (default https://localhost:8443), `EMULATOR_INSECURE=1` to skip cert validation if the dev cert is not trusted.
Tests configure the emulator via the admin API (app role on the API app, `email` optional access-token claim).
