using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace Dvigunity.EntraLocal.Aspire.Hosting.Tests.Integration;

/// <summary>
/// One emulator whose OTP receiver is a container in the same Aspire app model, wired with the
/// <c>WithOtpSendCallout(EndpointReference, ...)</c> overload. It does not depend on the container reaching the host.
/// </summary>
public sealed class CiamContainerReceiverFixture : IAsyncLifetime
{
    private static readonly TimeSpan ReceiverTimeout = TimeSpan.FromMinutes(2);

    public EmulatorHost Host { get; private set; } = default!;

    /// <summary>The receiver's published port on the host, used to read what it recorded.</summary>
    public int ReceiverPort { get; private set; }

    public async Task InitializeAsync()
    {
        if (!DockerEnvironment.Available || !DockerEnvironment.ImageHasCiam) return;

        ReceiverPort = EmulatorHost.FreePort();
        var seed = $$"""
            {
              "version": 1,
              "tenant": { "id": "{{CiamFixture.TenantId}}", "displayName": "External ID stand-in" },
              "includeBuiltInSeed": false,
              "apps": [
                { "appId": "{{CiamFixture.ClientAppId}}", "displayName": "Native client", "isConfidential": false },
                { "appId": "{{CiamFixture.ReceiverAppId}}", "displayName": "OTP receiver", "isConfidential": false, "appIdUri": "{{CiamFixture.ReceiverAppIdUri}}" }
              ]
            }
            """;
        Host = await EmulatorHost.StartAsync(
            TlsMode.PemFiles, seedFileContent: seed, ciamIssuer: true, nativeAuth: true,
            otpCalloutResource: CiamFixture.ReceiverAppIdUri, otpReceiverContainerPort: ReceiverPort);

        // The emulator waits for the receiver container to run, not to listen: poll until it answers.
        using var http = new HttpClient();
        var deadline = DateTime.UtcNow + ReceiverTimeout;
        var last = "no answer";
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                using var response = await http.GetAsync($"http://localhost:{ReceiverPort}/requests");
                if (response.IsSuccessStatusCode) return;
                last = $"{(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}";
            }
            catch (HttpRequestException e)
            {
                last = e.Message;
            }
            await Task.Delay(500);
        }
        throw new TimeoutException($"The receiver container did not answer on localhost:{ReceiverPort} within {ReceiverTimeout}: {last}");
    }

    public async Task DisposeAsync()
    {
        if (Host is not null) await Host.DisposeAsync();
    }
}

/// <summary>Needs ENTRA_LOCAL_TEST_IMAGE_HAS_CIAM=1 and a receiver image with node (ENTRA_LOCAL_TEST_RECEIVER_IMAGE, default node:24-slim).</summary>
public class CiamContainerReceiverTests(CiamContainerReceiverFixture fixture) : IClassFixture<CiamContainerReceiverFixture>
{
    private static readonly string UserName = $"container.user.{Guid.NewGuid():N}@example.test";

    private sealed record RecordedRequest(string? Authorization, string Body);

    [CiamFact]
    public async Task Native_sign_up_sends_the_code_to_a_container_receiver_with_a_verifiable_token()
    {
        var host = fixture.Host;
        using var http = new HttpClient { BaseAddress = new Uri(host.Origin) };

        var (startBody, startText) = await CiamEmulatorTests.PostSignUpAsync(http, "start", new()
        {
            ["client_id"] = CiamFixture.ClientAppId,
            ["username"] = UserName,
            ["challenge_type"] = "oob password redirect",
        });
        Assert.True(startBody.TryGetProperty("continuation_token", out var startToken), $"start returned no continuation_token: {startText}");

        var (challengeBody, challengeText) = await CiamEmulatorTests.PostSignUpAsync(http, "challenge", new()
        {
            ["client_id"] = CiamFixture.ClientAppId,
            ["continuation_token"] = startToken.GetString()!,
            ["challenge_type"] = "oob password redirect",
        });
        Assert.True(challengeBody.TryGetProperty("challenge_type", out var challengeType), $"challenge has no challenge_type: {challengeText}");
        Assert.True(challengeType.GetString() == "oob", $"challenge answered: {challengeText}");

        var matching = await WaitForRequestsAsync(UserName);
        Assert.True(matching.Count == 1, $"expected exactly one callout for {UserName}, got {matching.Count}: {JsonSerializer.Serialize(matching)}");
        var (authorization, body) = matching[0];
        var data = JsonDocument.Parse(body).RootElement.GetProperty("data");
        Assert.Equal("signUp", data.GetProperty("authenticationContext").GetProperty("requestType").GetString());
        var otp = data.GetProperty("otpContext");
        Assert.Equal(UserName, otp.GetProperty("identifier").GetString());
        Assert.Matches(new Regex("^[0-9]{8}$"), otp.GetProperty("oneTimeCode").GetString()!);

        Assert.True(authorization?.StartsWith("Bearer ", StringComparison.Ordinal) == true, $"Authorization header: '{authorization}', body: {body}");
        var jwt = authorization!["Bearer ".Length..];
        var configuration = await new ConfigurationManager<OpenIdConnectConfiguration>(
            host.DiscoveryEndpoint, new OpenIdConnectConfigurationRetriever(), new HttpDocumentRetriever())
            .GetConfigurationAsync(CancellationToken.None);
        var result = await new JsonWebTokenHandler().ValidateTokenAsync(jwt, new TokenValidationParameters
        {
            ValidIssuer = host.Issuer,
            ValidAudience = CiamFixture.ReceiverAppId,
            IssuerSigningKeys = configuration.SigningKeys,
        });
        Assert.True(result.IsValid, $"{result.Exception}\nrecorded request body: {body}");
        Assert.Equal("99045fe1-7639-4a75-9d4a-577b6ca3810f", EmulatorClient.Claims(jwt).GetProperty("azp").GetString());
    }

    /// <summary>The receiver's recorded requests whose body mentions the e-mail address, waiting up to 5 seconds for the first.</summary>
    private async Task<IReadOnlyList<RecordedRequest>> WaitForRequestsAsync(string email)
    {
        using var http = new HttpClient();
        var matching = new List<RecordedRequest>();
        for (var attempt = 0; attempt < 50 && matching.Count == 0; attempt++)
        {
            var json = await http.GetStringAsync($"http://localhost:{fixture.ReceiverPort}/requests");
            matching = [.. JsonDocument.Parse(json).RootElement.EnumerateArray()
                .Select(e => new RecordedRequest(
                    e.GetProperty("authorization").GetString(), e.GetProperty("body").GetString() ?? ""))
                .Where(r => r.Body.Contains(email, StringComparison.Ordinal))];
            if (matching.Count == 0) await Task.Delay(100);
        }
        return matching;
    }
}
