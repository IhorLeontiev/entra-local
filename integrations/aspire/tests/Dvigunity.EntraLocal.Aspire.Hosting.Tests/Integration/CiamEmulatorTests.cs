using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace Dvigunity.EntraLocal.Aspire.Hosting.Tests.Integration;

/// <summary>An in-process OTP receiver on every interface, so the emulator container reaches it as host.docker.internal.</summary>
internal sealed class OtpReceiver : IAsyncDisposable
{
    private const string ContinueBody =
        """{"data":{"@odata.type":"microsoft.graph.OnOtpSendResponseData","actions":[{"@odata.type":"microsoft.graph.OtpSend.continueWithDefaultBehavior"}]}}""";

    private readonly WebApplication _app;
    private readonly List<(string? Authorization, string Body)> _requests = [];

    private OtpReceiver(WebApplication app, int port)
    {
        _app = app;
        Port = port;
    }

    public int Port { get; }

    public IReadOnlyList<(string? Authorization, string Body)> Requests
    {
        get
        {
            lock (_requests) return [.. _requests];
        }
    }

    public static async Task<OtpReceiver> StartAsync()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls($"http://0.0.0.0:{port}");
        var app = builder.Build();
        var receiver = new OtpReceiver(app, port);
        app.MapPost("/cb", async (HttpContext ctx) =>
        {
            using var reader = new StreamReader(ctx.Request.Body);
            var body = await reader.ReadToEndAsync();
            lock (receiver._requests) receiver._requests.Add((ctx.Request.Headers.Authorization.ToString(), body));
            return Results.Text(ContinueBody, "application/json");
        });
        await app.StartAsync();

        // Warm the receiver up (JIT, routing, Kestrel) so the first real callout is not slow, then forget the request.
        using (var warmUp = new HttpClient())
        {
            using var response = await warmUp.PostAsync($"http://127.0.0.1:{port}/cb", new StringContent("{}"));
            response.EnsureSuccessStatusCode();
        }
        lock (receiver._requests) receiver._requests.Clear();
        return receiver;
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}

/// <summary>One emulator with the External ID helpers applied and an OTP receiver on the host.</summary>
public sealed class CiamFixture : IAsyncLifetime
{
    public const string TenantId = "55555555-5555-5555-5555-555555555555";
    public const string ClientAppId = "dddddddd-0000-0000-0000-000000000001";
    public const string ReceiverAppId = "dddddddd-0000-0000-0000-000000000002";
    public const string ReceiverAppIdUri = "api://otp-receiver";

    internal OtpReceiver Receiver { get; private set; } = default!;
    public EmulatorHost Host { get; private set; } = default!;

    public async Task InitializeAsync()
    {
        if (!DockerEnvironment.Available || Environment.GetEnvironmentVariable("ENTRA_LOCAL_TEST_IMAGE_HAS_CIAM") != "1") return;

        Receiver = await OtpReceiver.StartAsync();
        var seed = $$"""
            {
              "version": 1,
              "tenant": { "id": "{{TenantId}}", "displayName": "External ID stand-in" },
              "includeBuiltInSeed": false,
              "apps": [
                { "appId": "{{ClientAppId}}", "displayName": "Native client", "isConfidential": false },
                { "appId": "{{ReceiverAppId}}", "displayName": "OTP receiver", "isConfidential": false, "appIdUri": "{{ReceiverAppIdUri}}" }
              ]
            }
            """;
        Host = await EmulatorHost.StartAsync(
            TlsMode.PemFiles, seedFileContent: seed, ciamIssuer: true, nativeAuth: true,
            otpCalloutUrl: $"http://host.docker.internal:{Receiver.Port}/cb", otpCalloutResource: ReceiverAppIdUri);
    }

    public async Task DisposeAsync()
    {
        if (Host is not null) await Host.DisposeAsync();
        if (Receiver is not null) await Receiver.DisposeAsync();
    }
}

/// <summary>
/// Needs an image with the CIAM issuer, native authentication and the OTP send callout
/// (ENTRA_LOCAL_TEST_IMAGE_HAS_CIAM=1).
/// </summary>
public class CiamEmulatorTests(CiamFixture fixture) : IClassFixture<CiamFixture>
{
    private static readonly string UserName = $"new.user.{Guid.NewGuid():N}@example.test";

    private EmulatorHost Host => fixture.Host;

    [CiamFact]
    public async Task Discovery_issuer_is_the_external_id_form()
    {
        var expected = $"https://{CiamFixture.TenantId}.ciamlogin.com/{CiamFixture.TenantId}/v2.0";
        Assert.Equal(expected, Host.Issuer);

        var discovery = await Host.Client.DiscoveryAsync();
        Assert.Equal(expected, discovery.GetProperty("issuer").GetString());
        Assert.StartsWith($"https://localhost:{Host.Port}/", discovery.GetProperty("jwks_uri").GetString());
    }

    [CiamFact]
    public async Task Native_sign_up_sends_the_code_to_the_receiver_with_a_verifiable_token()
    {
        using var http = new HttpClient { BaseAddress = new Uri(Host.Origin) };
        var authority = $"/{CiamFixture.TenantId}";
        var form = new Dictionary<string, string>
        {
            ["client_id"] = CiamFixture.ClientAppId,
            ["username"] = UserName,
            ["challenge_type"] = "oob password redirect",
        };

        var start = await http.PostAsync($"{authority}/signup/v1.0/start", new FormUrlEncodedContent(form));
        var startText = await start.Content.ReadAsStringAsync();
        Assert.True(start.IsSuccessStatusCode, $"start: {(int)start.StatusCode} {startText}");
        var startBody = JsonDocument.Parse(startText).RootElement;
        // A redirect answer ({"challenge_type":"redirect"}) has no token: fail with the body instead of a KeyNotFound.
        Assert.True(startBody.TryGetProperty("continuation_token", out var startToken), $"start returned no continuation_token: {startText}");

        var challenge = await http.PostAsync($"{authority}/signup/v1.0/challenge", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = CiamFixture.ClientAppId,
            ["continuation_token"] = startToken.GetString()!,
            ["challenge_type"] = "oob password redirect",
        }));
        var challengeText = await challenge.Content.ReadAsStringAsync();
        Assert.True(challenge.IsSuccessStatusCode, $"challenge: {(int)challenge.StatusCode} {challengeText}");
        var challengeBody = JsonDocument.Parse(challengeText).RootElement;
        Assert.True(challengeBody.TryGetProperty("challenge_type", out var challengeType), $"challenge has no challenge_type: {challengeText}");
        Assert.True(challengeType.GetString() == "oob", $"challenge answered: {challengeText}");

        // Only this test's request: other tests or retries may also have reached the shared receiver.
        var (authorization, body) = Assert.Single(await WaitForRequestsAsync(UserName));
        var payload = JsonDocument.Parse(body).RootElement;
        Assert.Equal("signUp", payload.GetProperty("data").GetProperty("authenticationContext").GetProperty("requestType").GetString());
        var otp = payload.GetProperty("data").GetProperty("otpContext");
        Assert.Equal(UserName, otp.GetProperty("identifier").GetString());
        Assert.Matches(new Regex("^[0-9]{8}$"), otp.GetProperty("oneTimeCode").GetString()!);

        // The bearer validates against the emulator's own discovery document, as the receiver would validate it.
        Assert.StartsWith("Bearer ", authorization);
        var jwt = authorization!["Bearer ".Length..];
        var configuration = await new ConfigurationManager<OpenIdConnectConfiguration>(
            Host.DiscoveryEndpoint, new OpenIdConnectConfigurationRetriever(), new HttpDocumentRetriever())
            .GetConfigurationAsync(CancellationToken.None);
        var result = await new JsonWebTokenHandler().ValidateTokenAsync(jwt, new TokenValidationParameters
        {
            ValidIssuer = Host.Issuer,
            ValidAudience = CiamFixture.ReceiverAppId,
            IssuerSigningKeys = configuration.SigningKeys,
        });
        Assert.True(result.IsValid, result.Exception?.ToString());
        Assert.Equal("99045fe1-7639-4a75-9d4a-577b6ca3810f", EmulatorClient.Claims(jwt).GetProperty("azp").GetString());
    }

    /// <summary>The receiver's requests whose body mentions the e-mail address, waiting up to 5 seconds for the first.</summary>
    private async Task<IReadOnlyList<(string? Authorization, string Body)>> WaitForRequestsAsync(string email)
    {
        IReadOnlyList<(string? Authorization, string Body)> Matching() =>
            [.. fixture.Receiver.Requests.Where(r => r.Body.Contains(email, StringComparison.Ordinal))];

        for (var attempt = 0; attempt < 50 && Matching().Count == 0; attempt++)
            await Task.Delay(100);
        return Matching();
    }
}
