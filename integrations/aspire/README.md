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

- Request client-credentials tokens for `<api-app-guid>/.default` or `<app-id-uri>/.default`. The `aud` follows the
  API app's access token version: `<api-app-guid>` when the app has `requestedAccessTokenVersion: 2` or the emulator
  runs in External ID mode (`ISSUER` host `.ciamlogin.com`, or a directory file with `userFlows`); otherwise `aud`
  is the requested resource (for example `api://...`), as for an Entra v1 access token. See
  `docs/token-configuration.md` in the emulator repository, "Access-token version and `aud`". The API's
  `ValidAudience` must match.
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
| `WithNativeAuth(bool = true)` | `NATIVE_AUTH`. When on it also sets `SELF_SERVICE_SIGNUP`, `PASSWORD_RESET` and `REQUIRE_PASSWORD` to `true` (native flows need them); `WithNativeAuth(false)` sets only `NATIVE_AUTH=false`. A flag helper called later wins: `.WithNativeAuth().WithPasswordReset(false)`. Same account-takeover warning as `WithPasswordReset`. |
| `WithGraphWrites(bool = true)` | `GRAPH_WRITES`: Graph user writes and `$batch`. Also switches `GraphBaseUrl` to `<origin>/v1.0`. |
| `WithLogoutRedirect(bool = true)` | `LOGOUT_REDIRECT`: sign-out redirects to a registered `post_logout_redirect_uri`. |
| `WithCiamIssuer()` | `ISSUER=https://<tenantId>.ciamlogin.com/<tenantId>/v2.0` (External ID form) and the `Issuer` property. Resolved lazily, so a tenant id from a later `WithSeedFile` is used. |
| `WithOtpSendCallout(endpoint, pathAndQuery, resource, timeoutMs = 2000, maxRetries = 1)` | Sends one-time codes (native, hosted sign-up and hosted password reset) to a receiver through the emulator's OTP send callout (see [OTP send callout](../../docs/otp-send-callout.md)): `OTP_SEND_CALLOUT_URL` (the endpoint URL as the container sees it, plus `pathAndQuery`), `OTP_SEND_CALLOUT_RESOURCE`, `OTP_SEND_CALLOUT_TIMEOUT_MS` (200 to 2000), `OTP_SEND_CALLOUT_MAX_RETRIES` (0 to 1). Out-of-range values throw `ArgumentOutOfRangeException`. No `WaitFor` is added. |
| `WithOtpSendCallout(url, resource, timeoutMs = 2000, maxRetries = 1)` | Same with a fixed absolute http or https URL. |

The `Issuer`, `DiscoveryEndpoint` (`<authority>/v2.0/.well-known/openid-configuration`) and `GraphBaseUrl`
properties of the resource are available to code in the AppHost, and `WithEntraLocalEnvironment` can pass them to a
consumer through `issuerVar`, `discoveryEndpointVar` and `graphBaseUrlVar` (read lazily, so the helpers above may be
called after it). The helpers above only set environment variables, so they need an emulator image that knows
them. `ISSUER` has always been supported; `NATIVE_AUTH`, `GRAPH_WRITES`, `LOGOUT_REDIRECT` and the OTP callout
variables are new in image `0.1.3-dvigunity.1`, and an older image silently ignores them. The package default image
is `0.1.3-dvigunity.1`; keep that tag or a later one.

## Breaking changes (0.2.0-dvigunity.1)

- `WithEntraLocalEnvironment` gained three optional parameters (`issuerVar`, `discoveryEndpointVar`,
  `graphBaseUrlVar`). Source compatible; binary incompatible for libraries compiled against 0.1.x (recompile them).
- The new helpers need image `0.1.3-dvigunity.1` or later.
- Provisional: the OTP send callout now sends the code as `otpContext.onetimecode` (all lower case, as in
  Microsoft's sample receiver), not `otpContext.oneTimeCode`. A receiver written against the earlier output of this
  fork must read the new name. To be confirmed against a real tenant.

Tenant id: single source. `WithSeedFile` reads the file when the AppHost builds; a `tenant.id` in it becomes the
resource's `TenantId` and is what consumers receive. Passing a different `tenantId` to `AddEntraLocal` as well
throws. Without either, the tenant is `11111111-1111-1111-1111-111111111111`.

The default image is `ghcr.io/ihorleontiev/entra-local:<tag>` where the tag is fixed when the package is packed
(`-p:EntraLocalImageTag=...`), never `latest`. Override it with `.WithImageTag(...)` / `.WithImage(...)`.

## External ID (CIAM)

To stand in for an Entra External ID tenant, combine the helpers:

```csharp
var entra = builder.AddEntraLocal("entra")
    .WithSeedFile("directory.json")
    .WithCiamIssuer()
    .WithNativeAuth()
    .WithGraphWrites()
    .WithLogoutRedirect();

var api = builder.AddProject<Projects.MyApi>("api")
    .WithEntraLocalEnvironment(entra,
        issuerVar: "Auth__Issuer",
        discoveryEndpointVar: "Auth__DiscoveryEndpoint",
        graphBaseUrlVar: "Graph__BaseUrl");

entra.WithOtpSendCallout(api.GetEndpoint("http"), "/otp/callback", "<receiver app id or app id URI>");
```

- **CIAM issuer.** Tokens carry `https://<tenantId>.ciamlogin.com/<tenantId>/v2.0`, but discovery, token and JWKS
  stay on `https://localhost:<port>`. Validate against `DiscoveryEndpoint`, never against a URL derived from the
  issuer. SPAs also put `<tenantId>.ciamlogin.com` in MSAL `knownAuthorities`.
- **OTP callout.** Use the receiver's http endpoint: the emulator runs on Node, which does not trust the ASP.NET
  developer certificate for an https receiver. The `EndpointReference` overload resolves the receiver from the
  container's network (a host project becomes `host.docker.internal`). With the string overload on Linux Docker
  Engine, also add `WithContainerRuntimeArgs("--add-host=host.docker.internal:host-gateway")`. The receiver validates
  the bearer token against `DiscoveryEndpoint` (issuer, audience = the resource app id, `azp`).
- **Image.** These helpers need the package default image or later (see above); an older image ignores the settings.

See [the External ID recipe](../../docs/external-id-recipe.md) for the directory file and the client side.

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
