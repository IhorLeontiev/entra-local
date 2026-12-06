# External ID recipe

How to run Entra Local as a stand-in for a Microsoft Entra External ID (CIAM) tenant: one emulator per
tenant, a directory file that declares the apps, attributes and users, and the client settings that go with
it. Values such as `contoso-dev`, `example.test` and the GUIDs are placeholders.

> Never expose the emulator port. Native sign-up, password reset and the code outbox let anyone who can reach
> the port create or take over accounts. Keep it bound to `localhost` (or a trusted LAN while testing a phone).

## 1. Emulator settings

| Setting | Why |
|---|---|
| `ISSUER=https://<tenantId>.ciamlogin.com/<tenantId>/v2.0` | Tokens carry the External ID issuer. Discovery, token and JWKS URLs stay on the emulator origin. |
| `NATIVE_AUTH=true` | Native authentication endpoints (sign-in, sign-up, password reset). |
| `SELF_SERVICE_SIGNUP=true`, `PASSWORD_RESET=true`, `REQUIRE_PASSWORD=true` | Native sign-up and reset are gated by them. |
| `GRAPH_WRITES=true` | Graph user create, update, delete and `$batch`. The Graph base URL is then `<origin>/v1.0`. |
| `LOGOUT_REDIRECT=true` | Sign-out redirects to a registered `post_logout_redirect_uri`. |
| `OTP_SEND_CALLOUT_URL`, `OTP_SEND_CALLOUT_RESOURCE` | Deliver one-time codes to a receiver instead of the log (see section 6). Optional `OTP_SEND_CALLOUT_TIMEOUT_MS` (200 to 2000) and `OTP_SEND_CALLOUT_MAX_RETRIES` (0 to 1). |
| `SEED_FILE=/app/seed/directory.json` | The directory file from section 2. |

From an Aspire AppHost the same settings are `WithCiamIssuer()`, `WithNativeAuth()`, `WithGraphWrites()`,
`WithLogoutRedirect()`, `WithOtpSendCallout(...)` and `WithSeedFile(...)`; see the
[Aspire integration](../integrations/aspire/README.md). Run one emulator per tenant: the tenant id, issuer and
directory are per instance.

## 2. Directory file

The [directory file](directory-file.md) declares what the tenant contains. For an External ID stand-in:

- `tenant.id` and `tenant.domain` (the default issuer of user identities).
- Apps: the SPA or mobile client (public, with redirect URIs), the API (with `appIdUri`, scopes, app roles), and
  the receiver app of the OTP callout (an `appIdUri` the callout token is issued for).
- `extensionAppId` and `customAttributes` for extension attributes (wire name
  `extension_<extensionAppId without dashes>_<Name>`).
- `userFlows` for the attributes each app collects at sign-up.
- `users[].identities` (`emailAddress` or `userName`) and `users[].customAttributes`.

## 3. API validation (Microsoft.Identity.Web)

Set `Instance` to `https://localhost:<port>/`, `TenantId` and `ClientId` as for any emulator tenant. With the
CIAM issuer the token `iss` differs from the metadata origin, so keep the issuer and the discovery URL separate
if you configure `TokenValidationParameters` yourself: `ValidIssuer` is the CIAM issuer, metadata comes from
`<origin>/<tenantId>/v2.0/.well-known/openid-configuration`.

Client-credentials tokens: request the scope `<api app guid>/.default` (the bare GUID gives `aud=<guid>`; the
`api://` form gives `aud=api://...`, which Microsoft.Identity.Web rejects).

## 4. SPA (MSAL.js)

- `authority`: `https://localhost:<port>/<tenantId>`.
- `knownAuthorities`: `localhost:<port>` and `<tenantId>.ciamlogin.com` (External ID authorities are checked
  against this list).
- `postLogoutRedirectUri`: a redirect URI registered on an app in the file, with `LOGOUT_REDIRECT=true`.

See [MSAL client configuration](msal-client-config.md) for the other platforms.

## 5. Graph SDK

With `GRAPH_WRITES=true` the base URL is `<origin>/v1.0`. The .NET Graph SDK builds `$batch` step URLs from the
base path, so it must start with `/v1.0`; `/graph/v1.0` works for reads only.

```csharp
var credential = new ClientSecretCredential(tenantId, clientId, clientSecret, new ClientSecretCredentialOptions
{
    AuthorityHost = new Uri("https://localhost:8443"),
    DisableInstanceDiscovery = true,
});
var graph = new GraphServiceClient(credential, ["<api app guid>/.default"], "https://localhost:8443/v1.0");
```

The app-only token must come from an app in the directory file with a secret; the emulator accepts app-only
tokens for writes.

## 6. OTP receiver

With `OTP_SEND_CALLOUT_URL` set, the emulator POSTs the one-time code of native sign-up, sign-in and password
reset to the receiver, the way External ID calls a custom authentication extension.

- Use an http receiver URL. The emulator runs on Node, which does not trust the ASP.NET developer certificate.
- From a container the receiver on the host is `host.docker.internal`; on Linux Docker Engine add
  `--add-host=host.docker.internal:host-gateway` to the emulator container.
- The request carries `Authorization: Bearer <token>`. Validate it like any API token against the emulator
  discovery document: issuer = the CIAM issuer, audience = the GUID of the app named by
  `OTP_SEND_CALLOUT_RESOURCE`, `azp` = `99045fe1-7639-4a75-9d4a-577b6ca3810f` (the authentication events service).
- The body names the flow in `data.authenticationContext.requestType` (`signUp`, `signIn` or `passwordReset`),
  the address in `data.otpContext.identifier` and the code in `data.otpContext.oneTimeCode`.
- Answer 200 with the `continueWithDefaultBehavior` action:
  `{"data":{"@odata.type":"microsoft.graph.OnOtpSendResponseData","actions":[{"@odata.type":"microsoft.graph.OtpSend.continueWithDefaultBehavior"}]}}`.

## 7. Mobile on a LAN

A phone cannot reach `localhost` on the development machine.

- Set `PUBLIC_ORIGIN` to an origin the phone can reach (`https://<lan host>:<port>`) so discovery, JWKS and token
  URLs match what the client uses.
- The TLS certificate must list that host name or IP in its subject alternative names, and the phone must trust
  it. Use `TLS_CERT` and `TLS_KEY` for your own pair.
- The Android emulator reaches the host as `10.0.2.2`; add that address to the certificate as well.
- Bind to the LAN only for the test and close the port afterwards (see the warning at the top).
