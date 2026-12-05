using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;
using Xunit.Abstractions;

namespace Tests;

/// <summary>Collects log lines so failures can show the actual M.I.W. / IdentityModel messages.</summary>
public sealed class CapturingLoggerProvider : ILoggerProvider
{
    public readonly List<string> Lines = new();
    public ILogger CreateLogger(string categoryName) => new L(this, categoryName);
    public void Dispose() { }
    private sealed class L(CapturingLoggerProvider p, string cat) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel l) => true;
        public void Log<TState>(LogLevel l, EventId id, TState s, Exception? e, Func<TState, Exception?, string> f)
        {
            if (cat.StartsWith("Microsoft.Identity") || cat.Contains("Authentication") || cat.Contains("Authorization"))
                lock (p.Lines) p.Lines.Add($"[{l}] {cat}: {f(s, e)}{(e is null ? "" : " :: " + e.Message)}");
        }
    }
}

public sealed class Fixture : IAsyncLifetime
{
    public EmulatorClient Emulator = new();
    public CapturingLoggerProvider Logs = new();
    public WebApplicationFactory<Program> Factory = default!;
    public string ClientCredToken = default!, ClientCredApiUriToken = default!, DelegatedToken = default!, WrongAudToken = default!;

    public async Task InitializeAsync()
    {
        await Emulator.ConfigureAsync();
        var api = $"api://{EmulatorClient.ApiAppId}";
        // Resource given as the bare app GUID -> emulator emits aud = GUID (what real Entra v2 emits).
        ClientCredToken = await Emulator.ClientCredentialsAsync(EmulatorClient.ApiAppId);
        // Resource given as api://<guid> -> emulator emits aud = "api://<guid>" verbatim (differs from real Entra v2).
        ClientCredApiUriToken = await Emulator.ClientCredentialsAsync(api);
        DelegatedToken = await Emulator.DelegatedAsync($"{api}/access_as_user");
        // aud = the daemon app itself (api://<daemon>): valid signature/issuer, but not this API's audience.
        WrongAudToken = await Emulator.ClientCredentialsAsync($"api://{EmulatorClient.DaemonAppId}");
        Factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
            b.ConfigureServices(s => s.AddSingleton<ILoggerProvider>(Logs)));
    }

    public Task DisposeAsync() { Factory.Dispose(); Emulator.Dispose(); return Task.CompletedTask; }
}

public class MiwSmokeTests(Fixture f, ITestOutputHelper output) : IClassFixture<Fixture>
{
    private async Task<HttpResponseMessage> CallAsync(string? token)
    {
        var c = f.Factory.CreateClient();
        if (token != null) c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var res = await c.GetAsync("/whoami");
        string[] lines; lock (f.Logs.Lines) { lines = f.Logs.Lines.ToArray(); f.Logs.Lines.Clear(); }
        output.WriteLine($"HTTP {(int)res.StatusCode}; WWW-Authenticate: {string.Join(" | ", res.Headers.WwwAuthenticate)}");
        foreach (var l in lines) output.WriteLine(l);
        return res;
    }

    [Fact]
    public async Task ClientCredentials_token_is_accepted()
    {
        var c = EmulatorClient.Claims(f.ClientCredToken);
        output.WriteLine($"claims: {c}");
        Assert.True(c.TryGetProperty("roles", out _));
        Assert.Equal(HttpStatusCode.OK, (await CallAsync(f.ClientCredToken)).StatusCode);
    }

    [Fact]
    public async Task ClientCredentials_api_uri_audience_is_rejected_by_default_MIW()
    {
        output.WriteLine($"claims: {EmulatorClient.Claims(f.ClientCredApiUriToken)}");
        Assert.Equal(HttpStatusCode.Unauthorized, (await CallAsync(f.ClientCredApiUriToken)).StatusCode);
    }

    [Fact]
    public async Task ClientCredentials_api_uri_audience_is_accepted_with_ValidAudiences_tweak()
    {
        var factory = f.Factory.WithWebHostBuilder(b => b.ConfigureServices(s =>
            s.PostConfigure<Microsoft.AspNetCore.Authentication.JwtBearer.JwtBearerOptions>("Bearer", o =>
                o.TokenValidationParameters.ValidAudiences = new[] { EmulatorClient.ApiAppId, $"api://{EmulatorClient.ApiAppId}" })));
        var c = factory.CreateClient();
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", f.ClientCredApiUriToken);
        Assert.Equal(HttpStatusCode.OK, (await c.GetAsync("/whoami")).StatusCode);
    }

    [Fact]
    public async Task Delegated_token_is_accepted_with_scp_oid_tid_email()
    {
        var c = EmulatorClient.Claims(f.DelegatedToken);
        output.WriteLine($"claims: {c}");
        Assert.Contains("access_as_user", c.GetProperty("scp").GetString()!.Split(' '));
        Assert.True(c.TryGetProperty("oid", out _));
        Assert.True(c.TryGetProperty("tid", out _));
        Assert.True(c.TryGetProperty("email", out _), "optional access-token claim 'email' missing");
        var res = await CallAsync(f.DelegatedToken);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        output.WriteLine(await res.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Wrong_audience_is_401()
    {
        output.WriteLine($"claims: {EmulatorClient.Claims(f.WrongAudToken)}");
        Assert.Equal(HttpStatusCode.Unauthorized, (await CallAsync(f.WrongAudToken)).StatusCode);
    }

    private static readonly string CiamIssuer = $"https://{EmulatorClient.Tenant}.ciamlogin.com/{EmulatorClient.Tenant}/v2.0";

    /// <summary>Only meaningful when the emulator runs with ISSUER=https://&lt;tid&gt;.ciamlogin.com/&lt;tid&gt;/v2.0 (EXPECT_CIAM_ISSUER=1).</summary>
    [Fact]
    public async Task Issuer_is_consistent_across_discovery_token_and_jwks()
    {
        if (Environment.GetEnvironmentVariable("EXPECT_CIAM_ISSUER") != "1") return;
        using var http = new HttpClient(new HttpClientHandler { ServerCertificateCustomValidationCallback = (_, _, _, _) => true });
        var disco = System.Text.Json.JsonDocument.Parse(await http.GetStringAsync($"{EmulatorClient.Origin}/{EmulatorClient.Tenant}/v2.0/.well-known/openid-configuration"));
        var jwks = System.Text.Json.JsonDocument.Parse(await http.GetStringAsync($"{EmulatorClient.Origin}/{EmulatorClient.Tenant}/discovery/v2.0/keys"));
        Assert.Equal(CiamIssuer, disco.RootElement.GetProperty("issuer").GetString());
        Assert.Equal(CiamIssuer, EmulatorClient.Claims(f.DelegatedToken).GetProperty("iss").GetString());
        Assert.Equal(CiamIssuer, EmulatorClient.Claims(f.ClientCredToken).GetProperty("iss").GetString());
        Assert.All(jwks.RootElement.GetProperty("keys").EnumerateArray(), k => Assert.Equal(CiamIssuer, k.GetProperty("issuer").GetString()));
    }

    [Fact]
    public async Task No_token_is_401() =>
        Assert.Equal(HttpStatusCode.Unauthorized, (await CallAsync(null)).StatusCode);
}
