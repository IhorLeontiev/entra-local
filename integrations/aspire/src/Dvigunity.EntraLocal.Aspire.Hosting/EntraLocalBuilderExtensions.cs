using System.Globalization;
using System.Text.Json;
using Aspire.Hosting.ApplicationModel;

namespace Aspire.Hosting;

/// <summary>Extension methods for running the Entra Local emulator from an Aspire AppHost.</summary>
public static class EntraLocalBuilderExtensions
{
    private const string DataPath = "/app/data";
    private const string SeedContainerPath = "/app/seed/directory.json";
    private const string TlsCertContainerPath = "/app/tls/tls.crt";
    private const string TlsKeyContainerPath = "/app/tls/tls.key";

    /// <summary>
    /// Adds the Entra Local emulator container. It is published on https://localhost:<paramref name="port"/>
    /// (compat origin: issuer, discovery and token URLs all use that origin) and served with the ASP.NET Core
    /// developer certificate (run <c>dotnet dev-certs https --trust</c> once), or use
    /// <see cref="WithTlsCertificate"/> to supply your own PEM files.
    /// </summary>
    /// <param name="builder">The AppHost builder.</param>
    /// <param name="name">Resource name.</param>
    /// <param name="port">Host port; the container keeps listening on 8443 internally.</param>
    /// <param name="tenantId">Tenant id; defaults to <see cref="EntraLocalResource.DefaultTenantId"/> unless a seed file with <c>tenant.id</c> is added.</param>
    public static IResourceBuilder<EntraLocalResource> AddEntraLocal(
        this IDistributedApplicationBuilder builder, string name, int port = 8443, string? tenantId = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentOutOfRangeException.ThrowIfLessThan(port, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(port, 65535);
        if (tenantId is not null) tenantId = EntraLocalResource.NormalizeTenantId(tenantId, nameof(tenantId));

        var resource = new EntraLocalResource(name, port, tenantId);

        return builder.AddResource(resource)
            .WithImage(EntraLocalContainerImageTags.Image)
            .WithImageRegistry(EntraLocalContainerImageTags.Registry)
            .WithImageTag(EntraLocalContainerImageTags.Tag)
            .WithHttpsEndpoint(port: port, targetPort: EntraLocalResource.ContainerPort,
                name: EntraLocalResource.HttpsEndpointName, isProxied: false)
            .WithEnvironment("HOST", "0.0.0.0")
            .WithEnvironment("PORT", EntraLocalResource.ContainerPort.ToString())
            .WithEnvironment("ORIGIN_MODE", "compat")
            .WithEnvironment(ctx =>
            {
                ctx.EnvironmentVariables["PUBLIC_ORIGIN"] = resource.Origin;
                ctx.EnvironmentVariables["TENANT_ID"] = resource.TenantId;
            })
            .WithHttpsDeveloperCertificate()
            .WithHttpsCertificateConfiguration(ctx =>
            {
                ctx.EnvironmentVariables["TLS_CERT"] = ctx.CertificatePath;
                ctx.EnvironmentVariables["TLS_KEY"] = ctx.KeyPath;
                return Task.CompletedTask;
            })
            .WithHttpHealthCheck("/health", endpointName: EntraLocalResource.HttpsEndpointName)
            .ExcludeFromManifest();
    }

    /// <summary>Persists the emulator database (and generated state) in a Docker volume mounted at /app/data.</summary>
    public static IResourceBuilder<EntraLocalResource> WithDataVolume(
        this IResourceBuilder<EntraLocalResource> builder, string? name = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.WithVolume(name ?? VolumeNameGenerator.Generate(builder, "data"), DataPath);
    }

    /// <summary>
    /// Mounts a declarative directory file read-only at /app/seed/directory.json and sets <c>SEED_FILE</c>.
    /// The file is read now; if it has <c>tenant.id</c> that value becomes the resource's tenant id.
    /// Needs an emulator image that supports <c>SEED_FILE</c>.
    /// </summary>
    public static IResourceBuilder<EntraLocalResource> WithSeedFile(
        this IResourceBuilder<EntraLocalResource> builder, string path)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        var full = Path.GetFullPath(path, builder.ApplicationBuilder.AppHostDirectory);
        if (!File.Exists(full))
            throw new FileNotFoundException($"Entra Local seed file not found: {full}", full);

        var fileTenantId = ReadTenantId(full);
        var resource = builder.Resource;
        // Both ids are already normalised to lowercase, so an ordinal comparison is enough.
        if (fileTenantId is not null
            && resource.ExplicitTenantId is not null
            && resource.ExplicitTenantId != fileTenantId)
        {
            throw new InvalidOperationException(
                $"Entra Local resource '{resource.Name}' was given tenant id '{resource.ExplicitTenantId}' but the seed file '{full}' " +
                $"declares tenant.id '{fileTenantId}'. Remove one of them: the seed file is the single source of the tenant id.");
        }
        // Calling WithSeedFile again replaces the previous file (and its tenant id).
        resource.TenantId = fileTenantId ?? resource.ExplicitTenantId ?? EntraLocalResource.DefaultTenantId;
        RemoveMounts(resource, SeedContainerPath);

        return builder
            .WithBindMount(full, SeedContainerPath, isReadOnly: true)
            .WithEnvironment("SEED_FILE", SeedContainerPath);
    }

    /// <summary>
    /// Serves TLS with your own PEM certificate and key instead of the ASP.NET developer certificate
    /// (<c>TLS_CERT</c>/<c>TLS_KEY</c>). The key must be readable by the container user (<c>node</c>).
    /// </summary>
    public static IResourceBuilder<EntraLocalResource> WithTlsCertificate(
        this IResourceBuilder<EntraLocalResource> builder, string certPemPath, string keyPemPath)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(certPemPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(keyPemPath);

        var baseDir = builder.ApplicationBuilder.AppHostDirectory;
        var cert = Path.GetFullPath(certPemPath, baseDir);
        var key = Path.GetFullPath(keyPemPath, baseDir);
        if (!File.Exists(cert)) throw new FileNotFoundException($"TLS certificate not found: {cert}", cert);
        if (!File.Exists(key)) throw new FileNotFoundException($"TLS key not found: {key}", key);

        // Drop the developer-certificate wiring so the two sources never compete for TLS_CERT/TLS_KEY.
        builder.WithoutHttpsCertificate();
        foreach (var callback in builder.Resource.Annotations.OfType<HttpsCertificateConfigurationCallbackAnnotation>().ToList())
            builder.Resource.Annotations.Remove(callback);
        // Calling WithTlsCertificate again replaces the previous files.
        RemoveMounts(builder.Resource, TlsCertContainerPath, TlsKeyContainerPath);
        return builder
            .WithBindMount(cert, TlsCertContainerPath, isReadOnly: true)
            .WithBindMount(key, TlsKeyContainerPath, isReadOnly: true)
            .WithEnvironment("TLS_CERT", TlsCertContainerPath)
            .WithEnvironment("TLS_KEY", TlsKeyContainerPath);
    }

    /// <summary>Sets <c>SELF_SERVICE_SIGNUP</c> (needs an emulator image with the sign-up feature).</summary>
    public static IResourceBuilder<EntraLocalResource> WithSelfServiceSignUp(
        this IResourceBuilder<EntraLocalResource> builder, bool enabled = true) =>
        builder.WithEnvironment("SELF_SERVICE_SIGNUP", Flag(enabled));

    /// <summary>Sets <c>REQUIRE_PASSWORD</c>: sign-in asks for a password instead of an account picker.</summary>
    public static IResourceBuilder<EntraLocalResource> WithPasswordSignIn(
        this IResourceBuilder<EntraLocalResource> builder, bool enabled = true) =>
        builder.WithEnvironment("REQUIRE_PASSWORD", Flag(enabled));

    /// <summary>
    /// Sets <c>PASSWORD_RESET</c> (needs an emulator image with the feature). Anyone who can reach the port
    /// can take over any account while this is on; keep the emulator bound to localhost.
    /// </summary>
    public static IResourceBuilder<EntraLocalResource> WithPasswordReset(
        this IResourceBuilder<EntraLocalResource> builder, bool enabled = true) =>
        builder.WithEnvironment("PASSWORD_RESET", Flag(enabled));

    /// <summary>
    /// Sets <c>NATIVE_AUTH</c> (the native authentication API used by mobile and SPA External ID clients). When
    /// enabled it also sets <c>SELF_SERVICE_SIGNUP</c>, <c>PASSWORD_RESET</c> and <c>REQUIRE_PASSWORD</c> to true,
    /// because native flows need them; when disabled it only sets <c>NATIVE_AUTH=false</c>. Later flag helpers
    /// win, for example <c>.WithNativeAuth().WithPasswordReset(false)</c>. Anyone who can reach the port can take
    /// over any account while password reset is on; keep the emulator bound to localhost.
    /// </summary>
    public static IResourceBuilder<EntraLocalResource> WithNativeAuth(
        this IResourceBuilder<EntraLocalResource> builder, bool enabled = true)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.WithEnvironment("NATIVE_AUTH", Flag(enabled));
        if (!enabled) return builder;
        return builder
            .WithEnvironment("SELF_SERVICE_SIGNUP", Flag(true))
            .WithEnvironment("PASSWORD_RESET", Flag(true))
            .WithEnvironment("REQUIRE_PASSWORD", Flag(true));
    }

    /// <summary>
    /// Sets <c>GRAPH_WRITES</c> (Microsoft Graph write endpoints and batching) and makes
    /// <see cref="EntraLocalResource.GraphBaseUrl"/> use <c>{origin}/v1.0</c>.
    /// </summary>
    public static IResourceBuilder<EntraLocalResource> WithGraphWrites(
        this IResourceBuilder<EntraLocalResource> builder, bool enabled = true)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Resource.GraphWrites = enabled;
        return builder.WithEnvironment("GRAPH_WRITES", Flag(enabled));
    }

    /// <summary>
    /// Makes the emulator issue tokens with the Microsoft Entra External ID issuer
    /// <c>https://{tenantId}.ciamlogin.com/{tenantId}/v2.0</c> (sets <c>ISSUER</c>, resolved lazily so a tenant id
    /// from a later <see cref="WithSeedFile"/> is used) and updates <see cref="EntraLocalResource.Issuer"/>. Discovery,
    /// token and JWKS URLs stay on the localhost origin; point consumers at
    /// <see cref="EntraLocalResource.DiscoveryEndpoint"/> instead of deriving metadata from the issuer. SPAs also put
    /// <c>{tenantId}.ciamlogin.com</c> in MSAL <c>knownAuthorities</c>. Needs an emulator image with the
    /// <c>ISSUER</c> setting.
    /// </summary>
    public static IResourceBuilder<EntraLocalResource> WithCiamIssuer(
        this IResourceBuilder<EntraLocalResource> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var resource = builder.Resource;
        resource.CiamIssuer = true;
        return builder.WithEnvironment(ctx => ctx.EnvironmentVariables["ISSUER"] = resource.Issuer);
    }

    /// <summary>
    /// Sends one-time passcodes (OTP) to a receiver instead of only logging them, through the emulator's OTP send
    /// callout (docs/otp-send-callout.md in the repository), modelled on the Entra External ID custom authentication
    /// extension: the emulator POSTs each code to the receiver endpoint with a bearer token for
    /// <paramref name="resource"/>. Codes of native flows and of hosted sign-up and hosted password reset all go to
    /// the receiver. Only the <c>signUp</c> request type is documented by Microsoft; the <c>signIn</c> and
    /// <c>passwordReset</c> strings are provisional. Sets <c>OTP_SEND_CALLOUT_URL</c> (the endpoint URL as seen
    /// from the emulator container, so a host project resolves to <c>host.docker.internal</c>, followed by
    /// <paramref name="pathAndQuery"/>), <c>OTP_SEND_CALLOUT_RESOURCE</c>, <c>OTP_SEND_CALLOUT_TIMEOUT_MS</c> and
    /// <c>OTP_SEND_CALLOUT_MAX_RETRIES</c>. Use the receiver's http endpoint: Node does not trust the ASP.NET
    /// developer certificate. Does not add <c>WaitFor</c> (the receiver usually waits for the emulator). Needs an
    /// emulator image with the OTP send callout.
    /// </summary>
    /// <param name="builder">The emulator resource.</param>
    /// <param name="endpoint">The receiver endpoint, for example <c>api.GetEndpoint("http")</c>.</param>
    /// <param name="pathAndQuery">Starts with <c>/</c>, for example <c>/otp/callback?tenant=a</c>.</param>
    /// <param name="resource">App id (GUID) or app id URI of the application the callout token is issued for.</param>
    /// <param name="timeoutMs">Per-attempt timeout, 200 to 2000.</param>
    /// <param name="maxRetries">Retries after a failed attempt, 0 to 1.</param>
    public static IResourceBuilder<EntraLocalResource> WithOtpSendCallout(
        this IResourceBuilder<EntraLocalResource> builder, EndpointReference endpoint, string pathAndQuery,
        string resource, int timeoutMs = 2000, int maxRetries = 1)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentException.ThrowIfNullOrWhiteSpace(pathAndQuery);
        if (!pathAndQuery.StartsWith('/'))
            throw new ArgumentException($"pathAndQuery must start with '/', got '{pathAndQuery}'.", nameof(pathAndQuery));
        ValidateOtpCallout(resource, timeoutMs, maxRetries);

        var url = ReferenceExpression.Create($"{endpoint.Property(EndpointProperty.Url)}{pathAndQuery}");
        return builder
            .WithEnvironment("OTP_SEND_CALLOUT_URL", url)
            .WithOtpCalloutSettings(resource, timeoutMs, maxRetries);
    }

    /// <summary>
    /// Same as the <see cref="EndpointReference"/> overload with a fixed absolute http or https URL. From a
    /// container, <c>localhost</c> is the container itself: use <c>host.docker.internal</c> for a receiver on the
    /// host (on Linux Docker Engine also add <c>--add-host=host.docker.internal:host-gateway</c> with
    /// <c>WithContainerRuntimeArgs</c>).
    /// </summary>
    public static IResourceBuilder<EntraLocalResource> WithOtpSendCallout(
        this IResourceBuilder<EntraLocalResource> builder, string url, string resource,
        int timeoutMs = 2000, int maxRetries = 1)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(url);
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            throw new ArgumentException($"url must be an absolute http or https URL, got '{url}'.", nameof(url));
        ValidateOtpCallout(resource, timeoutMs, maxRetries);

        return builder
            .WithEnvironment("OTP_SEND_CALLOUT_URL", url)
            .WithOtpCalloutSettings(resource, timeoutMs, maxRetries);
    }

    private static IResourceBuilder<EntraLocalResource> WithOtpCalloutSettings(
        this IResourceBuilder<EntraLocalResource> builder, string resource, int timeoutMs, int maxRetries) =>
        builder
            .WithEnvironment("OTP_SEND_CALLOUT_RESOURCE", resource)
            .WithEnvironment("OTP_SEND_CALLOUT_TIMEOUT_MS", timeoutMs.ToString(CultureInfo.InvariantCulture))
            .WithEnvironment("OTP_SEND_CALLOUT_MAX_RETRIES", maxRetries.ToString(CultureInfo.InvariantCulture));

    private static void ValidateOtpCallout(string resource, int timeoutMs, int maxRetries)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(resource);
        ArgumentOutOfRangeException.ThrowIfLessThan(timeoutMs, 200);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(timeoutMs, 2000);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxRetries, 0);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxRetries, 1);
    }

    /// <summary>Sets <c>LOGOUT_REDIRECT</c> (honour <c>post_logout_redirect_uri</c> on sign-out).</summary>
    public static IResourceBuilder<EntraLocalResource> WithLogoutRedirect(
        this IResourceBuilder<EntraLocalResource> builder, bool enabled = true) =>
        builder.WithEnvironment("LOGOUT_REDIRECT", Flag(enabled));

    /// <summary>
    /// Passes the emulator settings to a Microsoft.Identity.Web consumer as <c>{section}__Instance</c>,
    /// <c>{section}__TenantId</c> and <c>{section}__ClientId</c>. Does not add <c>WaitFor</c>; add it if
    /// the consumer must start after the emulator is healthy.
    /// </summary>
    public static IResourceBuilder<T> WithEntraLocalIdentityWeb<T>(
        this IResourceBuilder<T> builder, IResourceBuilder<EntraLocalResource> entraLocal,
        string clientId, string section = "AzureAd") where T : IResourceWithEnvironment
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(entraLocal);
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        ArgumentException.ThrowIfNullOrWhiteSpace(section);

        // localhost values must never reach deployment output.
        if (builder.ApplicationBuilder.ExecutionContext.IsPublishMode) return builder;

        var entra = entraLocal.Resource;
        return builder.WithEnvironment(ctx =>
        {
            ctx.EnvironmentVariables[$"{section}__Instance"] = entra.Instance;
            ctx.EnvironmentVariables[$"{section}__TenantId"] = entra.TenantId;
            ctx.EnvironmentVariables[$"{section}__ClientId"] = clientId;
        });
    }

    /// <summary>
    /// Passes the emulator settings under caller-chosen environment variable names. A null name is skipped.
    /// The authority is <c>https://localhost:{port}/{tenantId}</c>, the instance has a trailing slash and
    /// known authorities is <c>localhost:{port}</c>. <paramref name="issuerVar"/>,
    /// <paramref name="discoveryEndpointVar"/> and <paramref name="graphBaseUrlVar"/> receive
    /// <see cref="EntraLocalResource.Issuer"/>, <see cref="EntraLocalResource.DiscoveryEndpoint"/> and
    /// <see cref="EntraLocalResource.GraphBaseUrl"/>; all values are read lazily, so <c>WithCiamIssuer</c> and
    /// <c>WithGraphWrites</c> may be called after this helper.
    /// </summary>
    public static IResourceBuilder<T> WithEntraLocalEnvironment<T>(
        this IResourceBuilder<T> builder, IResourceBuilder<EntraLocalResource> entraLocal,
        string? authorityVar = null, string? instanceVar = null, string? tenantIdVar = null,
        string? knownAuthoritiesVar = null, string? issuerVar = null, string? discoveryEndpointVar = null,
        string? graphBaseUrlVar = null) where T : IResourceWithEnvironment
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(entraLocal);

        if (builder.ApplicationBuilder.ExecutionContext.IsPublishMode) return builder;

        var entra = entraLocal.Resource;
        return builder.WithEnvironment(ctx =>
        {
            if (authorityVar is not null) ctx.EnvironmentVariables[authorityVar] = entra.Authority;
            if (instanceVar is not null) ctx.EnvironmentVariables[instanceVar] = entra.Instance;
            if (tenantIdVar is not null) ctx.EnvironmentVariables[tenantIdVar] = entra.TenantId;
            if (knownAuthoritiesVar is not null) ctx.EnvironmentVariables[knownAuthoritiesVar] = entra.KnownAuthority;
            if (issuerVar is not null) ctx.EnvironmentVariables[issuerVar] = entra.Issuer;
            if (discoveryEndpointVar is not null) ctx.EnvironmentVariables[discoveryEndpointVar] = entra.DiscoveryEndpoint;
            if (graphBaseUrlVar is not null) ctx.EnvironmentVariables[graphBaseUrlVar] = entra.GraphBaseUrl;
        });
    }

    private static string Flag(bool value) => value ? "true" : "false";

    private static void RemoveMounts(EntraLocalResource resource, params string[] targets)
    {
        foreach (var mount in resource.Annotations.OfType<ContainerMountAnnotation>()
                     .Where(m => targets.Contains(m.Target)).ToList())
            resource.Annotations.Remove(mount);
    }

    private static string? ReadTenantId(string file)
    {
        JsonDocument doc;
        try
        {
            // Strict JSON, like the emulator: no comments, no trailing commas.
            doc = JsonDocument.Parse(File.ReadAllText(file));
        }
        catch (JsonException e)
        {
            throw new InvalidOperationException($"Seed file '{file}' is not valid JSON: {e.Message}", e);
        }

        using (doc)
        {
            return ReadTenantId(doc.RootElement, file);
        }
    }

    private static string? ReadTenantId(JsonElement root, string file)
    {
        if (root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty("tenant", out var tenant)
            && tenant.ValueKind == JsonValueKind.Object
            && tenant.TryGetProperty("id", out var id))
        {
            var value = id.ValueKind == JsonValueKind.String ? id.GetString() : null;
            try
            {
                return EntraLocalResource.NormalizeTenantId(value ?? "", "tenant.id");
            }
            catch (ArgumentException e)
            {
                throw new InvalidOperationException($"Seed file '{file}': {e.Message}", e);
            }
        }
        return null;
    }
}
