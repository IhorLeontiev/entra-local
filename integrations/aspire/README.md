# Dvigunity.EntraLocal.Aspire.Hosting

.NET Aspire hosting integration for the [Entra Local](https://github.com/IhorLeontiev/entra-local) emulator, a local
Microsoft Entra ID / External ID look-alike. It runs the emulator container from your AppHost, serves it with the
ASP.NET Core developer certificate, and passes its settings to the projects that validate or request tokens.

> Prerelease. The Aspire developer-certificate API it relies on (`ASPIRECERTIFICATES001`) is experimental in Aspire 13.3.

## Prerequisites

- .NET 10 SDK, Aspire 13.3, Docker.
- A trusted developer certificate, once per machine: `dotnet dev-certs https --trust`.

The emulator is published on `https://localhost:<port>` (default 8443) in `ORIGIN_MODE=compat`, so the issuer,
discovery, token and JWKS URLs all use `https://localhost:<port>`.

## Quick start: an API project

```csharp
var entra = builder.AddEntraLocal("entra", port: 8443)
    .WithDataVolume();

builder.AddProject<Projects.MyApi>("api")
    .WithEntraLocalIdentityWeb(entra, clientId: "cccccccc-0000-0000-0000-000000000005")
    .WaitFor(entra); // optional: start the API after the emulator is healthy
```

`WithEntraLocalIdentityWeb` sets `AzureAd__Instance` (`https://localhost:8443/`), `AzureAd__TenantId` and
`AzureAd__ClientId`, which stock `AddMicrosoftIdentityWebApi(builder.Configuration.GetSection("AzureAd"))` accepts
without any `TokenValidationParameters` changes (tested with Microsoft.Identity.Web 4.3.0 and 4.14.2). Pass a
third argument to use another section name.

Notes for the API app in the emulator:

- Request client-credentials tokens for `<api-app-guid>/.default`. The `api://.../.default` form yields
  `aud=api://...`, which Microsoft.Identity.Web rejects.
- The API app needs an enabled Application app role, otherwise Microsoft.Identity.Web answers IDW10201 (no `scp`
  or `roles`).

## An SPA or any other consumer

```csharp
builder.AddViteApp("web", "../web")
    .WithEntraLocalEnvironment(entra,
        authorityVar: "VITE_AUTH_AUTHORITY",
        tenantIdVar: "VITE_AUTH_TENANT_ID",
        knownAuthoritiesVar: "VITE_AUTH_KNOWN_AUTHORITIES"); // localhost:8443
```

`WithEntraLocalEnvironment` takes arbitrary variable names (`null` skips one): authority
`https://localhost:<port>/<tenantId>`, instance with trailing slash, tenant id, and known authorities
`localhost:<port>` for MSAL.

## Configuration methods

| Method | Effect |
|---|---|
| `AddEntraLocal(name, port = 8443, tenantId = null)` | Container, https endpoint on the host `port` (container stays on 8443), `/health` check, dev certificate, excluded from the publish manifest. |
| `WithDataVolume(name = null)` | Volume at `/app/data`. Keep it when you use sign-up or other state: without it users get new ids every run. |
| `WithSeedFile(path)` | Read-only bind to `/app/seed/directory.json` and `SEED_FILE`. Needs an emulator image with the directory-file feature. |
| `WithTlsCertificate(certPem, keyPem)` | Your own PEM files instead of the developer certificate. |
| `WithSelfServiceSignUp(bool)`, `WithPasswordSignIn(bool)`, `WithPasswordReset(bool)` | `SELF_SERVICE_SIGNUP`, `REQUIRE_PASSWORD`, `PASSWORD_RESET`. Need an image that supports them. `PASSWORD_RESET` lets anyone who reaches the port take over any account. |

Tenant id: single source. `WithSeedFile` reads the file when the AppHost builds; a `tenant.id` in it becomes the
resource's `TenantId` and is what consumers receive. Passing a different `tenantId` to `AddEntraLocal` as well
throws. Without either, the tenant is `11111111-1111-1111-1111-111111111111`.

The default image is `ghcr.io/ihorleontiev/entra-local:<tag>` where the tag is fixed when the package is packed
(`-p:EntraLocalImageTag=...`), never `latest`. Override it with `.WithImageTag(...)` / `.WithImage(...)`.

## Limitations

- **Container-hosted consumers cannot validate tokens (v1).** The issuer and metadata live at
  `https://localhost:<port>`, and inside a container `localhost` is the container itself. Project and executable
  resources are fine. Containers that only need to send users to the emulator in a browser are fine too.
- The certificate is the host's developer certificate. The container user `node` (uid 1000) must be able to read the
  mounted key. It worked on Docker Desktop for Windows. On Linux hosts the files you pass to `WithTlsCertificate`
  must be world-readable (`chmod 644 tls.key`; `dotnet dev-certs https --export-path` writes 0600 files), otherwise
  the emulator fails to start. This is a development key, so the relaxed mode is acceptable. If Aspire's own mounted
  key is unreadable on your host, switch to `WithTlsCertificate`.
- The consumer helpers (`WithEntraLocalIdentityWeb`, `WithEntraLocalEnvironment`) do nothing in publish mode, so
  `localhost` values never reach deployment output (the emulator itself is excluded from the manifest too).
- Health checking runs from the AppHost over https, so the developer certificate must be trusted on the host.
- Fixed host port: two AppHosts using the same port conflict. Pick another `port` (the issuer changes with it).
