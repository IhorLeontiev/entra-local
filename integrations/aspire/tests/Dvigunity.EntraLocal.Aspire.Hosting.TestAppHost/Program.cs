using Aspire.Hosting;

// Minimal AppHost driven by the integration tests. Settings arrive as configuration
// (command-line args such as --EntraTest:Port=12345), so each test shapes its own emulator.
var builder = DistributedApplication.CreateBuilder(args);
var settings = builder.Configuration.GetSection("EntraTest");

var entra = builder.AddEntraLocal("entra", int.Parse(settings["Port"]!), settings["TenantId"]);

if (settings["Volume"] is { Length: > 0 } volume) entra.WithDataVolume(volume);

if (settings["Image"] is { Length: > 0 } image)
{
    // Swap the pinned ghcr.io default for the locally built image under test.
    var annotation = entra.Resource.Annotations.OfType<Aspire.Hosting.ApplicationModel.ContainerImageAnnotation>().Single();
    var colon = image.LastIndexOf(':');
    var hasTag = colon > image.LastIndexOf('/');
    annotation.Registry = null;
    annotation.Image = hasTag ? image[..colon] : image;
    annotation.Tag = hasTag ? image[(colon + 1)..] : "latest";
}

if (settings["TlsCert"] is { Length: > 0 } cert && settings["TlsKey"] is { Length: > 0 } key)
    entra.WithTlsCertificate(cert, key);

if (settings["SeedFile"] is { Length: > 0 } seed) entra.WithSeedFile(seed);

// External ID helpers (need an image with ISSUER, NATIVE_AUTH and the OTP send callout).
if (settings["CiamIssuer"] == "true") entra.WithCiamIssuer();
if (settings["NativeAuth"] == "true") entra.WithNativeAuth();
if (settings["OtpCalloutUrl"] is { Length: > 0 } calloutUrl && settings["OtpCalloutResource"] is { Length: > 0 } calloutResource)
{
    // No retries: a retry after a slow first request would deliver a second code and make assertions flaky.
    entra.WithOtpSendCallout(calloutUrl, calloutResource, maxRetries: 0);
    // Docker Desktop resolves host.docker.internal itself; Linux Docker Engine needs the host-gateway mapping (test only).
    if (OperatingSystem.IsLinux())
        entra.WithContainerRuntimeArgs("--add-host=host.docker.internal:host-gateway");
}

builder.Build().Run();

public partial class Program;
