using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace Dvigunity.EntraLocal.Aspire.Hosting.Tests.Integration;

/// <summary>Headless client for a running emulator: admin REST setup, discovery and client credentials.</summary>
public sealed class EmulatorClient : IDisposable
{
    public const string ApiAppId = "cccccccc-0000-0000-0000-000000000005";    // built-in seed: API, api://..., access_as_user
    public const string DaemonAppId = "cccccccc-0000-0000-0000-000000000002"; // built-in seed: confidential daemon
    public const string DaemonSecret = "daemon-app-secret";                  // built-in seed, dev-only
    public const string AppRole = "Aspire.Smoke";

    private readonly HttpClient _http;

    // Default handler: the OS must trust the certificate the emulator serves (the ASP.NET dev cert, via
    // `dotnet dev-certs https --trust`). That is also what Microsoft.Identity.Web needs to fetch metadata.
    public EmulatorClient(string origin, string tenantId)
    {
        Origin = origin;
        TenantId = tenantId;
        _http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = new Uri(origin) };
    }

    public string Origin { get; }
    public string TenantId { get; }

    public async Task<JsonElement> DiscoveryAsync()
    {
        var json = await _http.GetStringAsync($"/{TenantId}/v2.0/.well-known/openid-configuration");
        return JsonDocument.Parse(json).RootElement.Clone();
    }

    /// <summary>Gives the API app an enabled Application app role, so client-credentials tokens carry `roles` (else IDW10201).</summary>
    public async Task AddApplicationRoleAsync()
    {
        var res = await _http.PostAsJsonAsync($"/admin/api/apps/{ApiAppId}/roles",
            new { value = AppRole, displayName = "Aspire smoke", allowedMemberTypes = new[] { "Application" }, isEnabled = true });
        if (res.StatusCode is not (HttpStatusCode.Created or HttpStatusCode.OK or HttpStatusCode.Conflict))
            throw new InvalidOperationException($"add app role: {(int)res.StatusCode} {await res.Content.ReadAsStringAsync()}");
    }

    /// <summary>Client-credentials token for the API. The resource is requested as the bare app GUID: an api:// scope yields aud=api://..., which Microsoft.Identity.Web rejects.</summary>
    public Task<string> ClientCredentialsAsync(string resource = ApiAppId, string clientId = DaemonAppId, string secret = DaemonSecret) =>
        TokenAsync(new Dictionary<string, string>
        {
            ["grant_type"] = "client_credentials",
            ["client_id"] = clientId,
            ["client_secret"] = secret,
            ["scope"] = $"{resource}/.default",
        });

    private async Task<string> TokenAsync(Dictionary<string, string> form)
    {
        var res = await _http.PostAsync($"/{TenantId}/oauth2/v2.0/token", new FormUrlEncodedContent(form));
        var body = await res.Content.ReadAsStringAsync();
        if (!res.IsSuccessStatusCode)
            throw new InvalidOperationException($"token endpoint {(int)res.StatusCode}: {body}");
        return JsonDocument.Parse(body).RootElement.GetProperty("access_token").GetString()!;
    }

    public static JsonElement Claims(string jwt)
    {
        var payload = jwt.Split('.')[1].Replace('-', '+').Replace('_', '/');
        payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
        return JsonDocument.Parse(Convert.FromBase64String(payload)).RootElement.Clone();
    }

    public void Dispose() => _http.Dispose();
}
