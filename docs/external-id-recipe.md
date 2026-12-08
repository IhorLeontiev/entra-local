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

Client-credentials tokens: request the scope `<api app guid>/.default`. A scope on a registered app id URI
(`api://.../.default`) works too. With the CIAM issuer (`ISSUER` on `.ciamlogin.com`) or a directory file that
declares user flows, the emulator treats the resource app as requesting access-token version 2 and uses the app's GUID
as the audience, as Entra v2.0 does, so `aud` is the GUID either way. Set `requestedAccessTokenVersion: 1` on the app
to get the requested identifier (`api://...`) instead. Outside External ID mode an unset version keeps the requested
identifier as `aud`; see [Access-token version and `aud`](token-configuration.md#access-token-version-and-aud).

## 4. SPA (MSAL.js)

- `authority`: `https://localhost:<port>/<tenantId>`.
- `knownAuthorities`: `localhost:<port>` and `<tenantId>.ciamlogin.com` (External ID authorities are checked
  against this list).
- `postLogoutRedirectUri`: a redirect URI registered on an app in the file, with `LOGOUT_REDIRECT=true`.

See [MSAL client configuration](msal-client-config.md) for the other platforms.

**Authority forms.** With a directory file that sets `tenant.domain`, the `{tenant}` path segment also accepts
that domain and `<subdomain>.onmicrosoft.com` (case-insensitive), next to the GUID and `common`, `organizations`,
`consumers`. MSAL turns an authority `https://<subdomain>.ciamlogin.com/` into
`https://<subdomain>.ciamlogin.com/<subdomain>.onmicrosoft.com/`, so a client configured that way works against
`https://localhost:<port>/<subdomain>.onmicrosoft.com`. Every form resolves to the one configured tenant; the
`issuer` stays in GUID form (set `ISSUER` to the `ciamlogin.com` form as above). Without a directory domain only the
GUID and the literal aliases are accepted.

**Discovery.** In External ID mode (the issuer is on `.ciamlogin.com`, or the directory declares user flows) the
discovery document also carries what a `ciamlogin.com` document has: `request_uri_parameter_supported`,
`http_logout_supported`, `frontchannel_logout_supported`, `kerberos_endpoint`, `tenant_region_scope`,
`cloud_instance_name`, `cloud_graph_host_name`, `msgraph_host` and `rbac_url`. `tenant_region_scope` is a fixed
`NA` and `kerberos_endpoint` is advertised but not served. MSAL skips instance discovery
(`/common/discovery/instance`) for `.ciamlogin.com` authorities and reads the document from
`<authority>/v2.0/.well-known/openid-configuration`. Without External ID mode the document is unchanged.

## 5. Graph SDK

With `GRAPH_WRITES=true` the base URL is `<origin>/v1.0`. The .NET Graph SDK builds `$batch` step URLs from the
base path, so it must start with `/v1.0`; `/graph/v1.0` works for reads only.

```csharp
var credential = new ClientSecretCredential(tenantId, clientId, clientSecret, new ClientSecretCredentialOptions
{
    AuthorityHost = new Uri("https://localhost:8443"),
    DisableInstanceDiscovery = true,
});
var graph = new GraphServiceClient(credential, ["https://graph.microsoft.com/.default"],
    "https://localhost:8443/v1.0");
```

The scope is `https://graph.microsoft.com/.default`: the emulator validates `aud` against the Graph resource id
(see [Graph](graph.md)). The app-only token must come from an app in the directory file with a secret; the
emulator accepts app-only tokens for writes.

## 6. OTP receiver

With `OTP_SEND_CALLOUT_URL` set, the emulator POSTs one-time codes to the receiver, the way External ID calls a
custom authentication extension. The contract is the emulator's OTP send callout, described in
[OTP send callout](otp-send-callout.md) (added by that feature). Codes of native sign-up, sign-in and password
reset go to the receiver, and so do the codes of hosted sign-up and hosted password reset.

- Use an http receiver URL. The emulator runs on Node, which does not trust the ASP.NET developer certificate.
- From a container the receiver on the host is `host.docker.internal`; on Linux Docker Engine add
  `--add-host=host.docker.internal:host-gateway` to the emulator container.
- The request carries `Authorization: Bearer <token>`. Validate it like any API token against the emulator
  discovery document: issuer = the CIAM issuer, audience = the GUID of the app named by
  `OTP_SEND_CALLOUT_RESOURCE`, `azp` = `99045fe1-7639-4a75-9d4a-577b6ca3810f` (the well-known authentication
  events app id, which the emulator uses for these tokens).
- The body names the flow in `data.authenticationContext.requestType`, the address in
  `data.otpContext.identifier` and the code in `data.otpContext.onetimecode`. Microsoft documents only the
  `signUp` request type; the `signIn` and `passwordReset` strings are provisional until captured from a real
  tenant.
- Answer 200 with the `continueWithDefaultBehavior` action:
  `{"data":{"@odata.type":"microsoft.graph.OnOtpSendResponseData","actions":[{"@odata.type":"microsoft.graph.OtpSend.continueWithDefaultBehavior"}]}}`.

### Custom claims provider (OnTokenIssuanceStart)

With `TOKEN_ISSUANCE_CALLOUT_URL` and `TOKEN_ISSUANCE_CALLOUT_RESOURCE` set, the emulator calls a receiver while
it issues a delegated token (authorization code, device code, native authentication) and adds the claims the
receiver returns to the ID token and the access token. The token the receiver gets is validated like the one
above. See [Token issuance callout](token-issuance-callout.md).

## 6a. Social sign-in (Google, Facebook, Apple, custom OIDC)

Declare `identityProviders` and list them in a user flow; the hosted sign-in page then shows "Continue with
<provider>" buttons that lead to a simulated provider page (no network call), and `domain_hint=google.com`
skips the picker. ID and access tokens carry the `idp` claim. See [Federation](federation.md).

### Attribute collection (OnAttributeCollectionStart and OnAttributeCollectionSubmit)

With `ATTRIBUTE_COLLECTION_START_URL` and/or `ATTRIBUTE_COLLECTION_SUBMIT_URL` (plus
`ATTRIBUTE_COLLECTION_CALLOUT_RESOURCE`) set, the sign-up calls a receiver before the attribute page renders
(prefill values, block) and after the attributes are submitted (modify values, validation errors, block), on
the hosted pages and in native authentication. See [Attribute collection callout](attribute-collection-callout.md).

## 7. Mobile on a LAN

A phone cannot reach `localhost` on the development machine.

- Set `PUBLIC_ORIGIN` to an origin the phone can reach (`https://<lan host>:<port>`) so discovery, JWKS and token
  URLs match what the client uses.
- The TLS certificate must list that host name or IP in its subject alternative names, and the phone must trust
  it. Use `TLS_CERT` and `TLS_KEY` for your own pair.
- The Android emulator reaches the host as `10.0.2.2`; add that address to the certificate as well.
- Bind to the LAN only for the test and close the port afterwards (see the warning at the top).
