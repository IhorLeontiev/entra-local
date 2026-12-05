using System.Net;
using System.Net.Http.Headers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Identity.Web;
using Xunit;

namespace Dvigunity.EntraLocal.Aspire.Hosting.Tests.Integration;

/// <summary>Starts an emulator once per fixture. Does nothing (tests are skipped) when Docker is unavailable.</summary>
public abstract class EmulatorFixture(TlsMode mode) : IAsyncLifetime
{
    public EmulatorHost Host { get; private set; } = default!;

    public async Task InitializeAsync()
    {
        if (!DockerEnvironment.Available) return;
        Host = await EmulatorHost.StartAsync(mode);
    }

    public async Task DisposeAsync()
    {
        if (Host is not null) await Host.DisposeAsync();
    }
}

public sealed class PemFilesFixture() : EmulatorFixture(TlsMode.PemFiles);

public sealed class DeveloperCertificateFixture() : EmulatorFixture(TlsMode.AspireDeveloperCertificate);

/// <summary>Emulator served with PEM files (WithTlsCertificate): discovery, tokens and the Microsoft.Identity.Web smoke test.</summary>
public class PemFilesEmulatorTests(PemFilesFixture fixture) : IClassFixture<PemFilesFixture>
{
    private EmulatorHost Host => fixture.Host;

    [DockerFact]
    public async Task Discovery_issuer_uses_the_published_host_port()
    {
        var discovery = await Host.Client.DiscoveryAsync();
        Assert.Equal($"https://localhost:{Host.Port}/{Host.TenantId}/v2.0", discovery.GetProperty("issuer").GetString());
        Assert.StartsWith($"https://localhost:{Host.Port}/", discovery.GetProperty("token_endpoint").GetString());
        Assert.StartsWith($"https://localhost:{Host.Port}/", discovery.GetProperty("jwks_uri").GetString());
    }

    [DockerFact]
    public async Task Client_credentials_token_has_the_expected_issuer_audience_and_roles()
    {
        await Host.Client.AddApplicationRoleAsync();
        var claims = EmulatorClient.Claims(await Host.Client.ClientCredentialsAsync());

        Assert.Equal($"https://localhost:{Host.Port}/{Host.TenantId}/v2.0", claims.GetProperty("iss").GetString());
        Assert.Equal(EmulatorClient.ApiAppId, claims.GetProperty("aud").GetString());
        Assert.Equal(Host.TenantId, claims.GetProperty("tid").GetString());
        Assert.Contains(EmulatorClient.AppRole, claims.GetProperty("roles").EnumerateArray().Select(r => r.GetString()));
    }

    [DockerFact]
    public void Consumer_helper_values_match_the_running_emulator()
    {
        Assert.Equal($"https://localhost:{Host.Port}/", Host.ConsumerEnvironment["AzureAd__Instance"]);
        Assert.Equal(Host.TenantId, Host.ConsumerEnvironment["AzureAd__TenantId"]);
        Assert.Equal(EmulatorClient.ApiAppId, Host.ConsumerEnvironment["AzureAd__ClientId"]);
    }

    [DockerFact]
    public async Task Microsoft_Identity_Web_api_accepts_a_valid_token_and_rejects_a_wrong_audience()
    {
        await Host.Client.AddApplicationRoleAsync();
        var good = await Host.Client.ClientCredentialsAsync();
        var wrongAudience = await Host.Client.ClientCredentialsAsync(resource: EmulatorClient.DaemonAppId);

        // The API is configured only through the values WithEntraLocalIdentityWeb injects.
        await using var api = await MiwApi.StartAsync(Host.ConsumerEnvironment);

        Assert.Equal(HttpStatusCode.OK, (await api.GetAsync("/whoami", good)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await api.GetAsync("/whoami", wrongAudience)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await api.GetAsync("/whoami", null)).StatusCode);
    }
}

/// <summary>The default TLS path: Aspire's ASP.NET developer certificate (also shows the container user can read the mounted key).</summary>
public class DeveloperCertificateEmulatorTests(DeveloperCertificateFixture fixture) : IClassFixture<DeveloperCertificateFixture>
{
    [DockerFact]
    public async Task Emulator_becomes_healthy_and_serves_the_trusted_developer_certificate()
    {
        var host = fixture.Host;
        var discovery = await host.Client.DiscoveryAsync();
        Assert.Equal($"https://localhost:{host.Port}/{host.TenantId}/v2.0", discovery.GetProperty("issuer").GetString());
    }
}

/// <summary>Needs an image whose emulator supports SEED_FILE (ENTRA_LOCAL_TEST_IMAGE_HAS_SEED_FILE=1).</summary>
public class SeedFileEmulatorTests
{
    private const string SeedTenant = "44444444-4444-4444-4444-444444444444";

    [SeedFileFact]
    public async Task Seed_file_tenant_id_drives_the_emulator_and_the_consumer_values()
    {
        var seed = $$"""
            { "version": 1, "tenant": { "id": "{{SeedTenant}}", "displayName": "Seeded" }, "includeBuiltInSeed": true }
            """;
        await using var host = await EmulatorHost.StartAsync(TlsMode.PemFiles, seedFileContent: seed);

        Assert.Equal(SeedTenant, host.TenantId);
        var discovery = await host.Client.DiscoveryAsync();
        Assert.Equal($"https://localhost:{host.Port}/{SeedTenant}/v2.0", discovery.GetProperty("issuer").GetString());
        Assert.Equal(SeedTenant, host.ConsumerEnvironment["AzureAd__TenantId"]);
    }
}

/// <summary>An in-process minimal API configured exactly like a consumer project would be.</summary>
internal sealed class MiwApi : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly HttpClient _http;

    private MiwApi(WebApplication app, string baseUrl)
    {
        _app = app;
        _http = new HttpClient { BaseAddress = new Uri(baseUrl) };
    }

    public static async Task<MiwApi> StartAsync(IReadOnlyDictionary<string, string> environment)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        // Environment variables use "__" for the section separator; configuration keys use ":".
        builder.Configuration.AddInMemoryCollection(
            environment.Select(kv => new KeyValuePair<string, string?>(kv.Key.Replace("__", ":"), kv.Value)));
        builder.Services.AddAuthentication("Bearer")
            .AddMicrosoftIdentityWebApi(builder.Configuration.GetSection("AzureAd"));
        builder.Services.AddAuthorization();

        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapGet("/whoami", (HttpContext ctx) => ctx.User.Claims.Select(c => new { c.Type, c.Value })).RequireAuthorization();
        await app.StartAsync();

        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        return new MiwApi(app, address);
    }

    public Task<HttpResponseMessage> GetAsync(string path, string? bearer)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (bearer is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        return _http.SendAsync(request);
    }

    public async ValueTask DisposeAsync()
    {
        _http.Dispose();
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}
