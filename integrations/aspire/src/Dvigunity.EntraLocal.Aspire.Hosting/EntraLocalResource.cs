using System.Text.RegularExpressions;
using Aspire.Hosting.ApplicationModel;

namespace Aspire.Hosting;

/// <summary>An Entra Local emulator container resource.</summary>
public sealed partial class EntraLocalResource : ContainerResource, IResourceWithEndpoints
{
    /// <summary>The tenant id used when none is given and no seed file provides one.</summary>
    public static readonly string DefaultTenantId = "11111111-1111-1111-1111-111111111111";

    /// <summary>The port the emulator listens on inside the container.</summary>
    public static readonly int ContainerPort = 8443;

    /// <summary>Name of the https endpoint.</summary>
    public static readonly string HttpsEndpointName = "https";

    internal EntraLocalResource(string name, int port, string? explicitTenantId) : base(name)
    {
        Port = port;
        ExplicitTenantId = explicitTenantId;
        TenantId = explicitTenantId ?? DefaultTenantId;
    }

    /// <summary>The tenant id of the emulator directory (lowercase). Single source for the emulator and for consumers.</summary>
    public string TenantId { get; internal set; }

    /// <summary>The (normalised) tenant id passed to <c>AddEntraLocal</c>, if any.</summary>
    internal string? ExplicitTenantId { get; }

    /// <summary>True after <c>WithCiamIssuer</c>: <see cref="Issuer"/> uses the External ID (ciamlogin.com) form.</summary>
    internal bool CiamIssuer { get; set; }

    /// <summary>True after <c>WithGraphWrites</c>: <see cref="GraphBaseUrl"/> uses the <c>/v1.0</c> prefix.</summary>
    internal bool GraphWrites { get; set; }

    /// <summary>The fixed host port the emulator is published on.</summary>
    public int Port { get; }

    /// <summary>The origin every emulator URL (issuer, discovery, token) is based on: <c>https://localhost:{port}</c>.</summary>
    public string Origin => $"https://localhost:{Port}";

    /// <summary>The Microsoft.Identity.Web <c>Instance</c>: the origin with a trailing slash.</summary>
    public string Instance => Origin + "/";

    /// <summary>The authority: <c>https://localhost:{port}/{tenantId}</c>.</summary>
    public string Authority => $"{Origin}/{TenantId}";

    /// <summary>
    /// The <c>iss</c> claim the emulator puts in tokens: <c>{origin}/{tenantId}/v2.0</c>, or after
    /// <c>WithCiamIssuer</c> the External ID form <c>https://{tenantId}.ciamlogin.com/{tenantId}/v2.0</c>.
    /// </summary>
    public string Issuer => CiamIssuer
        ? $"https://{TenantId}.ciamlogin.com/{TenantId}/v2.0"
        : $"{Origin}/{TenantId}/v2.0";

    /// <summary>The OpenID Connect discovery document URL: <c>{authority}/v2.0/.well-known/openid-configuration</c>.</summary>
    public string DiscoveryEndpoint => $"{Authority}/v2.0/.well-known/openid-configuration";

    /// <summary>
    /// The Microsoft Graph base URL for SDK clients: <c>{origin}/v1.0</c> after <c>WithGraphWrites</c>, else
    /// <c>{origin}/graph/v1.0</c>. The compat host answers <c>/v1.0</c> only with Graph writes on; batching (a write
    /// feature) needs <c>/v1.0</c> as the first path segment for the .NET Graph SDK serializer, while reads also
    /// work on <c>/graph/v1.0</c>.
    /// </summary>
    public string GraphBaseUrl => GraphWrites ? $"{Origin}/v1.0" : $"{Origin}/graph/v1.0";

    /// <summary>The MSAL <c>knownAuthorities</c> entry: <c>localhost:{port}</c>.</summary>
    public string KnownAuthority => $"localhost:{Port}";

    /// <summary>Validates a hyphenated 8-4-4-4-12 GUID (the form the emulator accepts) and returns it lowercase.</summary>
    internal static string NormalizeTenantId(string value, string what)
    {
        if (!HyphenatedGuid().IsMatch(value) || !Guid.TryParse(value, out var guid))
            throw new ArgumentException($"{what} must be a hyphenated GUID (xxxxxxxx-xxxx-xxxx-xxxx-xxxxxxxxxxxx), got '{value}'.");
        return guid.ToString("D");
    }

    [GeneratedRegex("^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$")]
    private static partial Regex HyphenatedGuid();
}
