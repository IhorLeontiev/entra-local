using System.Net;
using System.Net.Sockets;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Testing;
using Microsoft.Extensions.Logging.Abstractions;

namespace Dvigunity.EntraLocal.Aspire.Hosting.Tests.Integration;

public enum TlsMode
{
    /// <summary>Aspire's ASP.NET developer certificate (WithHttpsDeveloperCertificate, the AddEntraLocal default).</summary>
    AspireDeveloperCertificate,

    /// <summary>The dev certificate exported as PEM files and passed to WithTlsCertificate.</summary>
    PemFiles,
}

/// <summary>A running emulator started through a real Aspire AppHost (DCP + Docker), see the TestAppHost project.</summary>
public sealed class EmulatorHost : IAsyncDisposable
{
    private static readonly TimeSpan StartupTimeout = TimeSpan.FromMinutes(3);

    private DistributedApplication? _app;
    private string? _scratch;
    private string? _volume;

    public int Port { get; private set; }

    /// <summary>The tenant id the AppHost model resolved (seed file, explicit id or default).</summary>
    public string TenantId { get; private set; } = "";

    public string Origin => $"https://localhost:{Port}";

    /// <summary>The discovery document URL the AppHost model resolved.</summary>
    public string DiscoveryEndpoint { get; private set; } = "";
    public EmulatorClient Client { get; private set; } = default!;

    /// <summary>Environment a consumer receives from WithEntraLocalIdentityWeb, resolved from the AppHost's own model.</summary>
    public Dictionary<string, string> ConsumerEnvironment { get; private set; } = default!;

    /// <summary>The <c>iss</c> claim the AppHost model resolved (the CIAM form after <c>WithCiamIssuer</c>).</summary>
    public string Issuer { get; private set; } = "";

    public static async Task<EmulatorHost> StartAsync(
        TlsMode mode, string? seedFileContent = null, bool ciamIssuer = false, bool nativeAuth = false,
        string? otpCalloutUrl = null, string? otpCalloutResource = null, int? otpReceiverContainerPort = null)
    {
        DockerEnvironment.EnsureImage();

        var host = new EmulatorHost
        {
            Port = FreePort(),
            _scratch = Directory.CreateTempSubdirectory("entra-local-aspire-it-").FullName,
            _volume = $"entra-local-test-{Guid.NewGuid():N}",
        };

        try
        {
            var args = new List<string>
            {
                $"--EntraTest:Port={host.Port}",
                $"--EntraTest:Volume={host._volume}",
                $"--EntraTest:Image={DockerEnvironment.Image}",
            };
            if (mode == TlsMode.PemFiles)
            {
                var (cert, key) = ExportDevCertificate(host._scratch);
                args.Add($"--EntraTest:TlsCert={cert}");
                args.Add($"--EntraTest:TlsKey={key}");
            }
            if (seedFileContent is not null)
            {
                var seed = Path.Combine(host._scratch, "directory.json");
                await File.WriteAllTextAsync(seed, seedFileContent);
                args.Add($"--EntraTest:SeedFile={seed}");
            }

            if (ciamIssuer) args.Add("--EntraTest:CiamIssuer=true");
            if (nativeAuth) args.Add("--EntraTest:NativeAuth=true");
            if (otpCalloutUrl is not null && otpCalloutResource is not null)
            {
                args.Add($"--EntraTest:OtpCalloutUrl={otpCalloutUrl}");
                args.Add($"--EntraTest:OtpCalloutResource={otpCalloutResource}");
            }

            if (otpReceiverContainerPort is { } receiverPort && otpCalloutResource is not null)
            {
                args.Add($"--EntraTest:OtpReceiverImage={DockerEnvironment.ReceiverImage}");
                args.Add($"--EntraTest:OtpReceiverPort={receiverPort}");
                args.Add($"--EntraTest:OtpCalloutResource={otpCalloutResource}");
            }

            var appHost = await DistributedApplicationTestingBuilder.CreateAsync<Program>([.. args]);
            var entra = appHost.Resources.OfType<EntraLocalResource>().Single();
            host.TenantId = entra.TenantId;
            host.Issuer = entra.Issuer;
            host.DiscoveryEndpoint = entra.DiscoveryEndpoint;

            // Resolve the consumer values through the real helper on the real resource, then drop the stand-in
            // consumer again so no extra container is started.
            var consumer = appHost.AddContainer("consumer", "unused")
                .WithEntraLocalIdentityWeb(appHost.CreateResourceBuilder(entra), EmulatorClient.ApiAppId);
            var result = await ExecutionConfigurationBuilder.Create(consumer.Resource)
                .WithEnvironmentVariablesConfig()
                .BuildAsync(new DistributedApplicationExecutionContext(DistributedApplicationOperation.Run), NullLogger.Instance, CancellationToken.None);
            host.ConsumerEnvironment = result.EnvironmentVariables.ToDictionary(kv => kv.Key, kv => kv.Value);
            appHost.Resources.Remove(consumer.Resource);

            host._app = await appHost.BuildAsync();

            // Remember the emulator's latest snapshot so a start-up timeout can say why it never got healthy.
            CustomResourceSnapshot? last = null;
            using var watch = new CancellationTokenSource();
            _ = Task.Run(async () =>
            {
                try
                {
                    await foreach (var e in host._app.ResourceNotifications.WatchAsync(watch.Token))
                    {
                        if (e.Resource.Name == "entra") last = e.Snapshot;
                    }
                }
                catch (OperationCanceledException)
                {
                }
            });

            try
            {
                await host._app.StartAsync().WaitAsync(StartupTimeout);
                await host._app.ResourceNotifications.WaitForResourceHealthyAsync("entra").WaitAsync(StartupTimeout);
            }
            catch (TimeoutException) when (last is not null)
            {
                var reports = string.Join("; ", last.HealthReports.Select(r => $"{r.Name}: {r.Status} {r.Description} {r.ExceptionText}"));
                throw new TimeoutException($"The emulator did not become healthy within {StartupTimeout}. State: {last.State?.Text}. Health: {reports}");
            }
            finally
            {
                watch.Cancel();
            }

            host.Client = new EmulatorClient(host.Origin, host.TenantId);
            return host;
        }
        catch
        {
            await host.DisposeAsync();
            throw;
        }
    }

    private static (string Cert, string Key) ExportDevCertificate(string dir)
    {
        var cert = Path.Combine(dir, "devcert.pem");
        var run = DockerEnvironment.Run("dotnet", ["dev-certs", "https", "--export-path", cert, "--format", "Pem", "--no-password"], TimeSpan.FromMinutes(1));
        var key = Path.Combine(dir, "devcert.key");
        if (!File.Exists(cert) || !File.Exists(key))
            throw new InvalidOperationException($"dotnet dev-certs could not export the developer certificate ({run.ExitCode}):\n{run.Output}");

        // On Linux/macOS dev-certs writes 0600 files; the container user (node, uid 1000) reads them through the bind mount.
        if (!OperatingSystem.IsWindows())
        {
            const UnixFileMode worldReadable = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;
            File.SetUnixFileMode(cert, worldReadable);
            File.SetUnixFileMode(key, worldReadable);
        }
        return (cert, key);
    }

    internal static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    public async ValueTask DisposeAsync()
    {
        Client?.Dispose();
        if (_app is not null)
        {
            try { await _app.DisposeAsync(); } catch { /* best effort */ }
        }
        if (_volume is not null) await RemoveVolumeAsync(_volume);
        if (_scratch is not null)
        {
            try { Directory.Delete(_scratch, recursive: true); } catch { /* best effort */ }
        }
    }

    /// <summary>The volume stays "in use" until DCP has removed the container, so retry for a while.</summary>
    private static async Task RemoveVolumeAsync(string volume)
    {
        for (var attempt = 0; attempt < 15; attempt++)
        {
            try
            {
                if (DockerEnvironment.Run("docker", ["volume", "rm", "-f", volume], TimeSpan.FromMinutes(1)).ExitCode == 0
                    && DockerEnvironment.Run("docker", ["volume", "inspect", volume], TimeSpan.FromMinutes(1)).ExitCode != 0)
                    return;
            }
            catch { /* retry */ }
            await Task.Delay(TimeSpan.FromSeconds(2));
        }
    }
}
