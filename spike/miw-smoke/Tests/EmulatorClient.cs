using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Tests;

/// <summary>Headless client for the entra-local emulator: admin REST setup, client credentials, auth code + PKCE.</summary>
public sealed class EmulatorClient : IDisposable
{
    public const string Tenant = "11111111-1111-1111-1111-111111111111";
    public const string ApiAppId = "cccccccc-0000-0000-0000-000000000005";      // seeded "Sample Full-stack API"
    public const string FrontSpaAppId = "cccccccc-0000-0000-0000-000000000004"; // seeded public SPA, redirect http://localhost:5173
    public const string DaemonAppId = "cccccccc-0000-0000-0000-000000000002";   // seeded confidential daemon
    public const string DaemonSecret = "daemon-app-secret";                    // seeded dev-only secret
    public const string AliceId = "aaaaaaaa-0000-0000-0000-000000000001";
    public const string SpaRedirect = "http://localhost:5173";
    public const string AppRole = "Spike.Read";

    public static readonly string Origin =
        (Environment.GetEnvironmentVariable("EMULATOR_URL") ?? "https://localhost:8443").TrimEnd('/');

    // Default handler: relies on the OS trusting the ASP.NET Core dev cert the emulator serves (TLS_CERT/TLS_KEY).
    // Set EMULATOR_INSECURE=1 to accept any cert instead (fallback when the dev cert is not trusted).
    private readonly HttpClient _http = new(
        Environment.GetEnvironmentVariable("EMULATOR_INSECURE") == "1"
            ? new HttpClientHandler { AllowAutoRedirect = false, ServerCertificateCustomValidationCallback = (_, _, _, _) => true }
            : new HttpClientHandler { AllowAutoRedirect = false })
    { BaseAddress = new Uri(Origin) };

    public async Task ConfigureAsync()
    {
        // Give the API app an enabled Application app role so client-credentials tokens carry `roles` (else IDW10201).
        var role = await _http.PostAsJsonAsync($"/admin/api/apps/{ApiAppId}/roles",
            new { value = AppRole, displayName = "Spike read", allowedMemberTypes = new[] { "Application" }, isEnabled = true });
        if (role.StatusCode != HttpStatusCode.Created && role.StatusCode != HttpStatusCode.Conflict)
            throw new Exception($"add role: {(int)role.StatusCode} {await role.Content.ReadAsStringAsync()}");

        // Optional access-token claim `email` on the API app.
        var patch = await _http.PatchAsJsonAsync($"/admin/api/apps/{ApiAppId}", new
        {
            optionalClaims = new { idToken = Array.Empty<object>(), accessToken = new[] { new { name = "email" } } },
        });
        if (!patch.IsSuccessStatusCode) throw new Exception($"patch optionalClaims: {(int)patch.StatusCode} {await patch.Content.ReadAsStringAsync()}");
    }

    public Task<string> ClientCredentialsAsync(string resource, string clientId = DaemonAppId, string secret = DaemonSecret) =>
        TokenAsync(new()
        {
            ["grant_type"] = "client_credentials", ["client_id"] = clientId,
            ["client_secret"] = secret, ["scope"] = $"{resource}/.default",
        });

    public async Task<string> DelegatedAsync(string scope)
    {
        var verifier = Base64Url(RandomNumberGenerator.GetBytes(32));
        var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        var q = new Dictionary<string, string>
        {
            ["client_id"] = FrontSpaAppId, ["response_type"] = "code", ["redirect_uri"] = SpaRedirect,
            ["scope"] = $"openid profile offline_access {scope}", ["code_challenge"] = challenge, ["code_challenge_method"] = "S256",
        };
        var page = await _http.GetAsync($"/{Tenant}/oauth2/v2.0/authorize?{await new FormUrlEncodedContent(q).ReadAsStringAsync()}");
        var html = await page.Content.ReadAsStringAsync();
        var m = Regex.Match(html, "name=\"__el_state\" value=\"([^\"]*)\"");
        if (!m.Success) throw new Exception($"no signed state in authorize page ({(int)page.StatusCode}): {html[..Math.Min(500, html.Length)]}");
        var state = WebUtility.HtmlDecode(m.Groups[1].Value);

        var submit = await _http.PostAsync($"/{Tenant}/oauth2/v2.0/authorize",
            new FormUrlEncodedContent(new Dictionary<string, string> { ["__el_state"] = state, ["__el_user"] = AliceId }));
        var location = submit.Headers.Location ?? throw new Exception($"no redirect after sign-in: {(int)submit.StatusCode}");
        var code = System.Web.HttpUtility.ParseQueryString(location.Query)["code"] ?? throw new Exception($"no code in {location}");

        return await TokenAsync(new()
        {
            ["grant_type"] = "authorization_code", ["client_id"] = FrontSpaAppId, ["code"] = code,
            ["redirect_uri"] = SpaRedirect, ["code_verifier"] = verifier, ["scope"] = q["scope"],
        });
    }

    private async Task<string> TokenAsync(Dictionary<string, string> form)
    {
        var res = await _http.PostAsync($"/{Tenant}/oauth2/v2.0/token", new FormUrlEncodedContent(form));
        var body = await res.Content.ReadAsStringAsync();
        if (!res.IsSuccessStatusCode) throw new Exception($"token endpoint {(int)res.StatusCode}: {body}");
        return JsonDocument.Parse(body).RootElement.GetProperty("access_token").GetString()!;
    }

    public static JsonElement Claims(string jwt)
    {
        var payload = jwt.Split('.')[1].Replace('-', '+').Replace('_', '/');
        payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
        return JsonDocument.Parse(Convert.FromBase64String(payload)).RootElement.Clone();
    }

    private static string Base64Url(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    public void Dispose() => _http.Dispose();
}
