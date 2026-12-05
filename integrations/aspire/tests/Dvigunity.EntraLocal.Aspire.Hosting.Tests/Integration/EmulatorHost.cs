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

    private DistributedApplication _app = default!;
    private string _scratch = default!;
    private string _volume = default!;

    public int Port { get; private set; }
    public string TenantId { get; private set; } = EntraLocalResource.DefaultTenantId;
    public string Origin => $"https://localhost:{Port}";
    public EmulatorClient Client { get; private set; } = default!;

    /// <summary>Environment a consumer would receive from WithEntraLocalIdentityWeb, resolved for this emulator.</summary>
    public Dictionary<string, string> ConsumerEnvironment { get; private set; } = default!;

    public static async Task<EmulatorHost> StartAsync(TlsMode mode, string? seedFileContent = null)
    {
        DockerEnvironment.EnsureImage();

        var host = new EmulatorHost
        {
            Port = FreePort(),
            _scratch = Directory.CreateTempSubdirectory("entra-local-aspire-it-").FullName,
            _volume = $"entra-local-test-{Guid.NewGuid():N}",
        };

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

        var appHost = await DistributedApplicationTestingBuilder.CreateAsync<Program>([.. args]);
        host.TenantId = appHost.Resources.OfType<EntraLocalResource>().Single().TenantId;

        host._app = await appHost.BuildAsync();
        await host._app.StartAsync().WaitAsync(StartupTimeout);
        await host._app.ResourceNotifications.WaitForResourceHealthyAsync("entra").WaitAsync(StartupTimeout);

        host.Client = new EmulatorClient(host.Origin, host.TenantId);
        host.ConsumerEnvironment = await ResolveConsumerEnvironmentAsync(host.Port, host.TenantId);
        return host;
    }

    /// <summary>The consumer env, computed from the same resource model (a separate builder, so no extra container is started).</summary>
    private static async Task<Dictionary<string, string>> ResolveConsumerEnvironmentAsync(int port, string tenantId)
    {
        var builder = DistributedApplication.CreateBuilder();
        var entra = builder.AddEntraLocal("entra", port, tenantId);
        var consumer = builder.AddContainer("consumer", "unused").WithEntraLocalIdentityWeb(entra, EmulatorClient.ApiAppId);
        var result = await ExecutionConfigurationBuilder.Create(consumer.Resource)
            .WithEnvironmentVariablesConfig()
            .BuildAsync(new DistributedApplicationExecutionContext(DistributedApplicationOperation.Run), NullLogger.Instance, CancellationToken.None);
        return result.EnvironmentVariables.ToDictionary(kv => kv.Key, kv => kv.Value);
    }

    private static (string Cert, string Key) ExportDevCertificate(string dir)
    {
        var cert = Path.Combine(dir, "devcert.pem");
        var run = DockerEnvironment.Run("dotnet", ["dev-certs", "https", "--export-path", cert, "--format", "Pem", "--no-password"], TimeSpan.FromMinutes(1));
        var key = Path.Combine(dir, "devcert.key");
        if (!File.Exists(cert) || !File.Exists(key))
            throw new InvalidOperationException($"dotnet dev-certs could not export the developer certificate ({run.ExitCode}):\n{run.Output}");
        return (cert, key);
    }

    private static int FreePort()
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
        if (_app is not null) await _app.DisposeAsync();
        try { DockerEnvironment.Run("docker", ["volume", "rm", "-f", _volume], TimeSpan.FromMinutes(1)); } catch { /* best effort */ }
        try { Directory.Delete(_scratch, recursive: true); } catch { /* best effort */ }
    }
}
