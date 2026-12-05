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

builder.Build().Run();

public partial class Program;
