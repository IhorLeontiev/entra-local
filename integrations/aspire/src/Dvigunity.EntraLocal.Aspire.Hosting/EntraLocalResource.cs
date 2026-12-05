using Aspire.Hosting.ApplicationModel;

namespace Aspire.Hosting;

/// <summary>An Entra Local emulator container resource.</summary>
public sealed class EntraLocalResource : ContainerResource, IResourceWithEndpoints
{
    /// <summary>The tenant id used when none is given and no seed file provides one.</summary>
    public const string DefaultTenantId = "11111111-1111-1111-1111-111111111111";

    /// <summary>The port the emulator listens on inside the container.</summary>
    public const int ContainerPort = 8443;

    /// <summary>Name of the https endpoint.</summary>
    public const string HttpsEndpointName = "https";

    internal EntraLocalResource(string name, int port, string? explicitTenantId) : base(name)
    {
        Port = port;
        ExplicitTenantId = explicitTenantId;
        TenantId = explicitTenantId ?? DefaultTenantId;
    }

    /// <summary>The tenant id of the emulator directory. Single source for the emulator and for consumers.</summary>
    public string TenantId { get; internal set; }

    /// <summary>The tenant id passed to <c>AddEntraLocal</c>, if any.</summary>
    internal string? ExplicitTenantId { get; }

    /// <summary>The fixed host port the emulator is published on.</summary>
    public int Port { get; }

    /// <summary>The origin every emulator URL (issuer, discovery, token) is based on: <c>https://localhost:{port}</c>.</summary>
    public string Origin => $"https://localhost:{Port}";

    /// <summary>The Microsoft.Identity.Web <c>Instance</c>: the origin with a trailing slash.</summary>
    public string Instance => Origin + "/";

    /// <summary>The authority: <c>https://localhost:{port}/{tenantId}</c>.</summary>
    public string Authority => $"{Origin}/{TenantId}";

    /// <summary>The MSAL <c>knownAuthorities</c> entry: <c>localhost:{port}</c>.</summary>
    public string KnownAuthority => $"localhost:{Port}";
}
