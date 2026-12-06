#pragma warning disable ASPIRECERTIFICATES001 // asserting on the (experimental) certificate annotations
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Dvigunity.EntraLocal.Aspire.Hosting.Tests;

public class ResourceModelTests : IDisposable
{
    private const string DefaultTenant = "11111111-1111-1111-1111-111111111111";
    private const string FileTenant = "22222222-2222-2222-2222-222222222222";

    private readonly string _dir = Directory.CreateTempSubdirectory("entra-local-aspire-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static IDistributedApplicationBuilder NewBuilder() => DistributedApplication.CreateBuilder();

    private string WriteFile(string name, string content)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllText(path, content);
        return path;
    }

    private static async Task<Dictionary<string, string>> EnvAsync(IResource resource)
    {
        var result = await ExecutionConfigurationBuilder.Create(resource)
            .WithEnvironmentVariablesConfig()
            .BuildAsync(new DistributedApplicationExecutionContext(DistributedApplicationOperation.Run), NullLogger.Instance, CancellationToken.None);
        return result.EnvironmentVariables.ToDictionary(kv => kv.Key, kv => kv.Value);
    }

    [Fact]
    public void Image_is_pinned_and_never_latest()
    {
        var entra = NewBuilder().AddEntraLocal("entra");
        var image = Assert.Single(entra.Resource.Annotations.OfType<ContainerImageAnnotation>());

        Assert.Equal("ghcr.io", image.Registry);
        Assert.Equal("ihorleontiev/entra-local", image.Image);
        Assert.Equal(EntraLocalContainerImageTags.Tag, image.Tag);
        Assert.NotEqual("latest", image.Tag);
        Assert.Equal("0.1.3-dvigunity.1", image.Tag);
    }

    [Fact]
    public void Https_endpoint_publishes_the_host_port_and_keeps_8443_in_the_container()
    {
        var entra = NewBuilder().AddEntraLocal("entra", port: 9443);
        var endpoint = Assert.Single(entra.Resource.Annotations.OfType<EndpointAnnotation>());

        Assert.Equal("https", endpoint.Name);
        Assert.Equal("https", endpoint.UriScheme);
        Assert.Equal(9443, endpoint.Port);
        Assert.Equal(8443, endpoint.TargetPort);
        Assert.False(endpoint.IsProxied);
    }

    [Fact]
    public async Task Default_environment()
    {
        var entra = NewBuilder().AddEntraLocal("entra");
        var env = await EnvAsync(entra.Resource);

        Assert.Equal("0.0.0.0", env["HOST"]);
        Assert.Equal("8443", env["PORT"]);
        Assert.Equal("compat", env["ORIGIN_MODE"]);
        Assert.Equal("https://localhost:8443", env["PUBLIC_ORIGIN"]);
        Assert.Equal(DefaultTenant, env["TENANT_ID"]);
        Assert.DoesNotContain("SEED_FILE", env.Keys);
        Assert.DoesNotContain("SELF_SERVICE_SIGNUP", env.Keys);
    }

    [Fact]
    public async Task Custom_port_and_tenant_flow_into_environment_and_properties()
    {
        var tenant = "33333333-3333-3333-3333-333333333333";
        var entra = NewBuilder().AddEntraLocal("entra", 9443, tenant);
        var env = await EnvAsync(entra.Resource);

        Assert.Equal("8443", env["PORT"]); // the container port never changes
        Assert.Equal("https://localhost:9443", env["PUBLIC_ORIGIN"]);
        Assert.Equal(tenant, env["TENANT_ID"]);
        Assert.Equal(tenant, entra.Resource.TenantId);
        Assert.Equal(9443, entra.Resource.Port);
        Assert.Equal("https://localhost:9443", entra.Resource.Origin);
        Assert.Equal("https://localhost:9443/", entra.Resource.Instance);
        Assert.Equal($"https://localhost:9443/{tenant}", entra.Resource.Authority);
    }

    [Fact]
    public void Non_guid_tenant_is_rejected() =>
        Assert.Throws<ArgumentException>(() => NewBuilder().AddEntraLocal("entra", tenantId: "not-a-guid"));

    [Fact]
    public void Health_check_manifest_exclusion_and_certificate_annotations_are_present()
    {
        var entra = NewBuilder().AddEntraLocal("entra");
        var annotations = entra.Resource.Annotations;

        Assert.Contains(annotations, a => a is HealthCheckAnnotation);
        Assert.Contains(annotations, a => a is ManifestPublishingCallbackAnnotation);
        Assert.Contains(annotations, a => a is HttpsCertificateAnnotation);
        Assert.Contains(annotations, a => a is HttpsCertificateConfigurationCallbackAnnotation);
    }

    [Fact]
    public void Data_volume_mounts_at_app_data()
    {
        var entra = NewBuilder().AddEntraLocal("entra").WithDataVolume();
        var mount = Assert.Single(entra.Resource.Annotations.OfType<ContainerMountAnnotation>());

        Assert.Equal(ContainerMountType.Volume, mount.Type);
        Assert.Equal("/app/data", mount.Target);
        Assert.False(mount.IsReadOnly);
        Assert.False(string.IsNullOrEmpty(mount.Source));
    }

    [Fact]
    public void Data_volume_accepts_an_explicit_name()
    {
        var entra = NewBuilder().AddEntraLocal("entra").WithDataVolume("my-entra-data");
        Assert.Equal("my-entra-data", Assert.Single(entra.Resource.Annotations.OfType<ContainerMountAnnotation>()).Source);
    }

    [Fact]
    public async Task Seed_file_is_a_read_only_bind_and_sets_SEED_FILE()
    {
        var seed = WriteFile("directory.json", "{ \"users\": [] }");
        var entra = NewBuilder().AddEntraLocal("entra").WithSeedFile(seed);

        var mount = Assert.Single(entra.Resource.Annotations.OfType<ContainerMountAnnotation>());
        Assert.Equal(ContainerMountType.BindMount, mount.Type);
        Assert.Equal(seed, mount.Source);
        Assert.Equal("/app/seed/directory.json", mount.Target);
        Assert.True(mount.IsReadOnly);
        Assert.Equal("/app/seed/directory.json", (await EnvAsync(entra.Resource))["SEED_FILE"]);
        Assert.Equal(DefaultTenant, entra.Resource.TenantId);
    }

    [Fact]
    public async Task Seed_file_tenant_id_becomes_the_resource_tenant_id()
    {
        var seed = WriteFile("directory.json", $"{{ \"tenant\": {{ \"id\": \"{FileTenant}\" }} }}");
        var entra = NewBuilder().AddEntraLocal("entra").WithSeedFile(seed);

        Assert.Equal(FileTenant, entra.Resource.TenantId);
        Assert.Equal($"https://localhost:8443/{FileTenant}", entra.Resource.Authority);
        Assert.Equal(FileTenant, (await EnvAsync(entra.Resource))["TENANT_ID"]);
    }

    [Fact]
    public void Seed_file_tenant_id_matching_the_explicit_id_is_accepted()
    {
        var seed = WriteFile("directory.json", $"{{ \"tenant\": {{ \"id\": \"{FileTenant.ToUpperInvariant()}\" }} }}");
        var entra = NewBuilder().AddEntraLocal("entra", tenantId: FileTenant).WithSeedFile(seed);
        Assert.Equal(FileTenant, entra.Resource.TenantId, ignoreCase: true);
    }

    [Fact]
    public void Seed_file_tenant_id_conflicting_with_the_explicit_id_throws()
    {
        var seed = WriteFile("directory.json", $"{{ \"tenant\": {{ \"id\": \"{FileTenant}\" }} }}");
        var ex = Assert.Throws<InvalidOperationException>(() =>
            NewBuilder().AddEntraLocal("entra", tenantId: "33333333-3333-3333-3333-333333333333").WithSeedFile(seed));

        Assert.Contains(FileTenant, ex.Message);
        Assert.Contains("33333333-3333-3333-3333-333333333333", ex.Message);
    }

    [Fact]
    public void Seed_file_without_tenant_keeps_an_explicit_id()
    {
        var seed = WriteFile("directory.json", "{ \"users\": [] }");
        var entra = NewBuilder().AddEntraLocal("entra", tenantId: FileTenant).WithSeedFile(seed);
        Assert.Equal(FileTenant, entra.Resource.TenantId);
    }

    [Fact]
    public void Missing_seed_file_throws() =>
        Assert.Throws<FileNotFoundException>(() =>
            NewBuilder().AddEntraLocal("entra").WithSeedFile(Path.Combine(_dir, "nope.json")));

    [Fact]
    public void Seed_file_with_an_invalid_tenant_id_throws()
    {
        var seed = WriteFile("directory.json", "{ \"tenant\": { \"id\": \"nope\" } }");
        Assert.Throws<InvalidOperationException>(() => NewBuilder().AddEntraLocal("entra").WithSeedFile(seed));
    }

    [Fact]
    public async Task Tls_certificate_binds_pem_files_and_replaces_the_developer_certificate()
    {
        var cert = WriteFile("tls.pem", "cert");
        var key = WriteFile("tls.key", "key");
        var entra = NewBuilder().AddEntraLocal("entra").WithTlsCertificate(cert, key);

        var mounts = entra.Resource.Annotations.OfType<ContainerMountAnnotation>().ToList();
        Assert.Equal(2, mounts.Count);
        Assert.All(mounts, m => Assert.True(m.IsReadOnly));
        Assert.Contains(mounts, m => m.Source == cert && m.Target == "/app/tls/tls.crt");
        Assert.Contains(mounts, m => m.Source == key && m.Target == "/app/tls/tls.key");

        var env = await EnvAsync(entra.Resource);
        Assert.Equal("/app/tls/tls.crt", env["TLS_CERT"]);
        Assert.Equal("/app/tls/tls.key", env["TLS_KEY"]);
        var https = Assert.Single(entra.Resource.Annotations.OfType<HttpsCertificateAnnotation>());
        Assert.False(https.UseDeveloperCertificate);
        Assert.Null(https.Certificate);
        Assert.DoesNotContain(entra.Resource.Annotations, a => a is HttpsCertificateConfigurationCallbackAnnotation);
    }

    [Fact]
    public void Tls_certificate_requires_existing_files()
    {
        var cert = WriteFile("tls.pem", "cert");
        Assert.Throws<FileNotFoundException>(() =>
            NewBuilder().AddEntraLocal("entra").WithTlsCertificate(cert, Path.Combine(_dir, "missing.key")));
    }

    [Fact]
    public async Task Feature_flags_set_the_fixed_environment_names()
    {
        var entra = NewBuilder().AddEntraLocal("entra")
            .WithSelfServiceSignUp().WithPasswordSignIn().WithPasswordReset();
        var env = await EnvAsync(entra.Resource);

        Assert.Equal("true", env["SELF_SERVICE_SIGNUP"]);
        Assert.Equal("true", env["REQUIRE_PASSWORD"]);
        Assert.Equal("true", env["PASSWORD_RESET"]);
    }

    [Fact]
    public async Task Feature_flags_can_be_switched_off()
    {
        var entra = NewBuilder().AddEntraLocal("entra")
            .WithSelfServiceSignUp(false).WithPasswordSignIn(false).WithPasswordReset(false);
        var env = await EnvAsync(entra.Resource);

        Assert.Equal("false", env["SELF_SERVICE_SIGNUP"]);
        Assert.Equal("false", env["REQUIRE_PASSWORD"]);
        Assert.Equal("false", env["PASSWORD_RESET"]);
    }

    [Fact]
    public async Task Native_auth_sets_the_four_flags()
    {
        var env = await EnvAsync(NewBuilder().AddEntraLocal("entra").WithNativeAuth().Resource);

        Assert.Equal("true", env["NATIVE_AUTH"]);
        Assert.Equal("true", env["SELF_SERVICE_SIGNUP"]);
        Assert.Equal("true", env["PASSWORD_RESET"]);
        Assert.Equal("true", env["REQUIRE_PASSWORD"]);
    }

    [Fact]
    public async Task Native_auth_disabled_sets_only_its_own_flag()
    {
        var env = await EnvAsync(NewBuilder().AddEntraLocal("entra").WithNativeAuth(false).Resource);

        Assert.Equal("false", env["NATIVE_AUTH"]);
        Assert.DoesNotContain("SELF_SERVICE_SIGNUP", env.Keys);
        Assert.DoesNotContain("PASSWORD_RESET", env.Keys);
        Assert.DoesNotContain("REQUIRE_PASSWORD", env.Keys);
    }

    [Fact]
    public async Task A_later_flag_helper_wins_over_native_auth()
    {
        var env = await EnvAsync(NewBuilder().AddEntraLocal("entra").WithNativeAuth().WithPasswordReset(false).Resource);

        Assert.Equal("true", env["NATIVE_AUTH"]);
        Assert.Equal("false", env["PASSWORD_RESET"]);
        Assert.Equal("true", env["SELF_SERVICE_SIGNUP"]);
    }

    [Fact]
    public async Task Graph_writes_and_logout_redirect_set_their_variables()
    {
        var on = await EnvAsync(NewBuilder().AddEntraLocal("entra").WithGraphWrites().WithLogoutRedirect().Resource);
        Assert.Equal("true", on["GRAPH_WRITES"]);
        Assert.Equal("true", on["LOGOUT_REDIRECT"]);

        var off = await EnvAsync(NewBuilder().AddEntraLocal("entra").WithGraphWrites(false).WithLogoutRedirect(false).Resource);
        Assert.Equal("false", off["GRAPH_WRITES"]);
        Assert.Equal("false", off["LOGOUT_REDIRECT"]);
    }

    [Fact]
    public async Task Ciam_issuer_sets_ISSUER_and_the_Issuer_property()
    {
        var entra = NewBuilder().AddEntraLocal("entra", 9443);
        Assert.Equal($"https://localhost:9443/{DefaultTenant}/v2.0", entra.Resource.Issuer);

        entra.WithCiamIssuer();
        var expected = $"https://{DefaultTenant}.ciamlogin.com/{DefaultTenant}/v2.0";
        Assert.Equal(expected, entra.Resource.Issuer);
        Assert.Equal(expected, (await EnvAsync(entra.Resource))["ISSUER"]);
    }

    [Fact]
    public async Task Ciam_issuer_follows_a_seed_file_tenant_added_afterwards()
    {
        var seed = WriteFile("directory.json", $"{{ \"tenant\": {{ \"id\": \"{FileTenant}\" }} }}");
        var entra = NewBuilder().AddEntraLocal("entra").WithCiamIssuer();
        entra.WithSeedFile(seed);

        var expected = $"https://{FileTenant}.ciamlogin.com/{FileTenant}/v2.0";
        Assert.Equal(expected, entra.Resource.Issuer);
        Assert.Equal(expected, (await EnvAsync(entra.Resource))["ISSUER"]);
    }

    [Fact]
    public void Discovery_endpoint_is_derived_from_the_authority()
    {
        var entra = NewBuilder().AddEntraLocal("entra", 9443).WithCiamIssuer();
        Assert.Equal($"https://localhost:9443/{DefaultTenant}/v2.0/.well-known/openid-configuration", entra.Resource.DiscoveryEndpoint);
    }

    [Fact]
    public async Task Environment_helper_passes_issuer_discovery_and_graph_urls_lazily()
    {
        var builder = NewBuilder();
        var entra = builder.AddEntraLocal("entra", 9443);
        var web = builder.AddContainer("web", "img").WithEntraLocalEnvironment(
            entra, issuerVar: "ISS", discoveryEndpointVar: "DISC", graphBaseUrlVar: "GRAPH");
        entra.WithCiamIssuer().WithGraphWrites(); // after the consumer: values are read lazily
        var env = await EnvAsync(web.Resource);

        Assert.Equal($"https://{DefaultTenant}.ciamlogin.com/{DefaultTenant}/v2.0", env["ISS"]);
        Assert.Equal($"https://localhost:9443/{DefaultTenant}/v2.0/.well-known/openid-configuration", env["DISC"]);
        Assert.Equal("https://localhost:9443/v1.0", env["GRAPH"]);
    }

    [Fact]
    public async Task Otp_callout_with_a_url_sets_the_four_variables()
    {
        var entra = NewBuilder().AddEntraLocal("entra")
            .WithOtpSendCallout("http://host.docker.internal:5000/cb?x=1", "api://otp-receiver", 500, 0);
        var env = await EnvAsync(entra.Resource);

        Assert.Equal("http://host.docker.internal:5000/cb?x=1", env["OTP_SEND_CALLOUT_URL"]);
        Assert.Equal("api://otp-receiver", env["OTP_SEND_CALLOUT_RESOURCE"]);
        Assert.Equal("500", env["OTP_SEND_CALLOUT_TIMEOUT_MS"]);
        Assert.Equal("0", env["OTP_SEND_CALLOUT_MAX_RETRIES"]);
    }

    [Fact]
    public async Task Otp_callout_defaults_are_the_emulator_maximums()
    {
        var entra = NewBuilder().AddEntraLocal("entra").WithOtpSendCallout("https://receiver.test/cb", "res");
        var env = await EnvAsync(entra.Resource);

        Assert.Equal("2000", env["OTP_SEND_CALLOUT_TIMEOUT_MS"]);
        Assert.Equal("1", env["OTP_SEND_CALLOUT_MAX_RETRIES"]);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not a url")]
    [InlineData("/relative")]
    [InlineData("ftp://receiver.test/cb")]
    public void Otp_callout_with_a_url_rejects_an_invalid_url(string url)
    {
        var entra = NewBuilder().AddEntraLocal("entra");
        var e = Assert.Throws<ArgumentException>(() => entra.WithOtpSendCallout(url, "res"));
        Assert.Equal("url", e.ParamName);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public void Otp_callout_with_a_url_rejects_a_blank_resource(string resource)
    {
        var entra = NewBuilder().AddEntraLocal("entra");
        var e = Assert.Throws<ArgumentException>(() => entra.WithOtpSendCallout("http://receiver.test/cb", resource));
        Assert.Equal("resource", e.ParamName);
    }

    [Theory]
    [InlineData(199, 1, "timeoutMs")]
    [InlineData(2001, 1, "timeoutMs")]
    [InlineData(2000, -1, "maxRetries")]
    [InlineData(2000, 2, "maxRetries")]
    public void Otp_callout_with_a_url_rejects_out_of_range_limits(int timeoutMs, int maxRetries, string parameter)
    {
        var entra = NewBuilder().AddEntraLocal("entra");
        var e = Assert.Throws<ArgumentOutOfRangeException>(() =>
            entra.WithOtpSendCallout("http://receiver.test/cb", "res", timeoutMs, maxRetries));
        Assert.Equal(parameter, e.ParamName);
    }

    [Theory]
    [InlineData("", "pathAndQuery")]
    [InlineData("cb", "pathAndQuery")]
    public void Otp_callout_with_an_endpoint_rejects_a_bad_path(string path, string parameter)
    {
        var builder = NewBuilder();
        var entra = builder.AddEntraLocal("entra");
        var api = builder.AddContainer("api", "img").WithHttpEndpoint(targetPort: 8080, name: "http");
        var e = Assert.Throws<ArgumentException>(() => entra.WithOtpSendCallout(api.GetEndpoint("http"), path, "res"));
        Assert.Equal(parameter, e.ParamName);
    }

    [Fact]
    public void Otp_callout_with_an_endpoint_rejects_a_blank_resource()
    {
        var builder = NewBuilder();
        var entra = builder.AddEntraLocal("entra");
        var api = builder.AddContainer("api", "img").WithHttpEndpoint(targetPort: 8080, name: "http");
        var e = Assert.Throws<ArgumentException>(() => entra.WithOtpSendCallout(api.GetEndpoint("http"), "/cb", ""));
        Assert.Equal("resource", e.ParamName);
    }

    [Theory]
    [InlineData(199, 1, "timeoutMs")]
    [InlineData(2001, 1, "timeoutMs")]
    [InlineData(2000, -1, "maxRetries")]
    [InlineData(2000, 2, "maxRetries")]
    public void Otp_callout_with_an_endpoint_rejects_out_of_range_limits(int timeoutMs, int maxRetries, string parameter)
    {
        var builder = NewBuilder();
        var entra = builder.AddEntraLocal("entra");
        var api = builder.AddContainer("api", "img").WithHttpEndpoint(targetPort: 8080, name: "http");
        var e = Assert.Throws<ArgumentOutOfRangeException>(() =>
            entra.WithOtpSendCallout(api.GetEndpoint("http"), "/cb", "res", timeoutMs, maxRetries));
        Assert.Equal(parameter, e.ParamName);
    }

    [Fact]
    public async Task Otp_callout_with_an_endpoint_defers_the_url_to_aspire()
    {
        var builder = NewBuilder();
        var entra = builder.AddEntraLocal("entra");
        var api = builder.AddContainer("api", "img").WithHttpEndpoint(targetPort: 8080, name: "http");
        entra.WithOtpSendCallout(api.GetEndpoint("http"), "/cb?x=1", "api://otp-receiver");

        // Run the environment callbacks without resolving: the URL stays a ReferenceExpression.
        var env = new Dictionary<string, object>();
        var context = new EnvironmentCallbackContext(
            new DistributedApplicationExecutionContext(DistributedApplicationOperation.Run), environmentVariables: env);
        foreach (var annotation in entra.Resource.Annotations.OfType<EnvironmentCallbackAnnotation>())
            await annotation.Callback(context);

        var url = Assert.IsType<ReferenceExpression>(env["OTP_SEND_CALLOUT_URL"]);
        Assert.Equal("{0}/cb?x=1", url.Format);
        var provider = Assert.IsType<EndpointReferenceExpression>(Assert.Single(url.ValueProviders));
        Assert.Equal(EndpointProperty.Url, provider.Property);
        Assert.Equal("http", provider.Endpoint.EndpointName);
        Assert.Same(api.Resource, provider.Endpoint.Resource);
        Assert.Equal("api://otp-receiver", env["OTP_SEND_CALLOUT_RESOURCE"]);
        Assert.Equal("2000", env["OTP_SEND_CALLOUT_TIMEOUT_MS"]);
        Assert.Equal("1", env["OTP_SEND_CALLOUT_MAX_RETRIES"]);
    }

    [Fact]
    public void Graph_base_url_follows_graph_writes()
    {
        var entra = NewBuilder().AddEntraLocal("entra", 9443);
        Assert.Equal("https://localhost:9443/graph/v1.0", entra.Resource.GraphBaseUrl);

        entra.WithGraphWrites();
        Assert.Equal("https://localhost:9443/v1.0", entra.Resource.GraphBaseUrl);

        entra.WithGraphWrites(false);
        Assert.Equal("https://localhost:9443/graph/v1.0", entra.Resource.GraphBaseUrl);
    }

    [Fact]
    public async Task Identity_web_helper_uses_the_default_section()
    {
        var builder = NewBuilder();
        var entra = builder.AddEntraLocal("entra", 9443);
        var api = builder.AddContainer("api", "img").WithEntraLocalIdentityWeb(entra, "client-1");
        var env = await EnvAsync(api.Resource);

        Assert.Equal("https://localhost:9443/", env["AzureAd__Instance"]);
        Assert.Equal(DefaultTenant, env["AzureAd__TenantId"]);
        Assert.Equal("client-1", env["AzureAd__ClientId"]);
    }

    [Fact]
    public async Task Identity_web_helper_supports_a_custom_section_and_follows_a_later_seed_tenant()
    {
        var seed = WriteFile("directory.json", $"{{ \"tenant\": {{ \"id\": \"{FileTenant}\" }} }}");
        var builder = NewBuilder();
        var entra = builder.AddEntraLocal("entra");
        var api = builder.AddContainer("api", "img").WithEntraLocalIdentityWeb(entra, "client-1", "EntraExternalId");
        entra.WithSeedFile(seed); // added after the consumer: the value is resolved lazily
        var env = await EnvAsync(api.Resource);

        Assert.Equal(FileTenant, env["EntraExternalId__TenantId"]);
        Assert.Equal("https://localhost:8443/", env["EntraExternalId__Instance"]);
        Assert.Equal("client-1", env["EntraExternalId__ClientId"]);
        Assert.DoesNotContain("AzureAd__Instance", env.Keys);
    }

    [Fact]
    public async Task Environment_helper_uses_arbitrary_names_and_skips_nulls()
    {
        var builder = NewBuilder();
        var entra = builder.AddEntraLocal("entra", 9443);
        var web = builder.AddContainer("web", "img").WithEntraLocalEnvironment(
            entra, authorityVar: "AUTH_AUTHORITY", knownAuthoritiesVar: "AUTH_KNOWN", tenantIdVar: "AUTH_TENANT");
        var env = await EnvAsync(web.Resource);

        Assert.Equal($"https://localhost:9443/{DefaultTenant}", env["AUTH_AUTHORITY"]);
        Assert.Equal("localhost:9443", env["AUTH_KNOWN"]);
        Assert.Equal(DefaultTenant, env["AUTH_TENANT"]);
        Assert.DoesNotContain(env.Keys, k => k.Contains("Instance", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Tenant_id_is_normalised_to_lowercase()
    {
        var entra = NewBuilder().AddEntraLocal("entra", tenantId: "AAAAAAAA-BBBB-CCCC-DDDD-EEEEEEEEEEEE");
        Assert.Equal("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee", entra.Resource.TenantId);
    }

    [Theory]
    [InlineData("11111111111111111111111111111111")]
    [InlineData("{11111111-1111-1111-1111-111111111111}")]
    [InlineData("(11111111-1111-1111-1111-111111111111)")]
    [InlineData(" 11111111-1111-1111-1111-111111111111")]
    public void Only_the_hyphenated_guid_form_is_accepted(string tenantId) =>
        Assert.Throws<ArgumentException>(() => NewBuilder().AddEntraLocal("entra", tenantId: tenantId));

    [Fact]
    public void Seed_file_is_parsed_as_strict_json()
    {
        var withComment = WriteFile("comment.json", "{ // c\n \"tenant\": { \"id\": \"" + FileTenant + "\" } }");
        var trailingComma = WriteFile("comma.json", "{ \"tenant\": { \"id\": \"" + FileTenant + "\", } }");

        Assert.Throws<InvalidOperationException>(() => NewBuilder().AddEntraLocal("entra").WithSeedFile(withComment));
        Assert.Throws<InvalidOperationException>(() => NewBuilder().AddEntraLocal("entra").WithSeedFile(trailingComma));
    }

    [Fact]
    public void Seed_file_tenant_id_must_be_hyphenated()
    {
        var seed = WriteFile("directory.json", "{ \"tenant\": { \"id\": \"22222222222222222222222222222222\" } }");
        Assert.Throws<InvalidOperationException>(() => NewBuilder().AddEntraLocal("entra").WithSeedFile(seed));
    }

    [Fact]
    public void Calling_WithSeedFile_twice_replaces_the_previous_file_and_tenant()
    {
        var first = WriteFile("first.json", "{ \"tenant\": { \"id\": \"" + FileTenant + "\" } }");
        var second = WriteFile("second.json", "{ \"users\": [] }");
        var entra = NewBuilder().AddEntraLocal("entra").WithSeedFile(first).WithSeedFile(second);

        var mount = Assert.Single(entra.Resource.Annotations.OfType<ContainerMountAnnotation>());
        Assert.Equal(second, mount.Source);
        Assert.Equal(DefaultTenant, entra.Resource.TenantId);
    }

    [Fact]
    public void Calling_WithTlsCertificate_twice_replaces_the_previous_files()
    {
        var cert1 = WriteFile("a.pem", "1");
        var key1 = WriteFile("a.key", "1");
        var cert2 = WriteFile("b.pem", "2");
        var key2 = WriteFile("b.key", "2");
        var entra = NewBuilder().AddEntraLocal("entra").WithTlsCertificate(cert1, key1).WithTlsCertificate(cert2, key2);

        var mounts = entra.Resource.Annotations.OfType<ContainerMountAnnotation>().ToList();
        Assert.Equal(2, mounts.Count);
        Assert.Contains(mounts, m => m.Source == cert2 && m.Target == "/app/tls/tls.crt");
        Assert.Contains(mounts, m => m.Source == key2 && m.Target == "/app/tls/tls.key");
    }

    [Fact]
    public void Relative_paths_resolve_against_the_AppHost_directory()
    {
        WriteFile("directory.json", "{ \"users\": [] }");
        WriteFile("tls.pem", "c");
        WriteFile("tls.key", "k");
        var builder = DistributedApplication.CreateBuilder(new DistributedApplicationOptions { ProjectDirectory = _dir });
        Assert.Equal(Path.GetFullPath(_dir), Path.GetFullPath(builder.AppHostDirectory));

        var entra = builder.AddEntraLocal("entra").WithSeedFile("directory.json").WithTlsCertificate("tls.pem", "tls.key");

        var sources = entra.Resource.Annotations.OfType<ContainerMountAnnotation>().Select(m => m.Source).ToList();
        Assert.Contains(Path.Combine(Path.GetFullPath(_dir), "directory.json"), sources);
        Assert.Contains(Path.Combine(Path.GetFullPath(_dir), "tls.pem"), sources);
        Assert.Contains(Path.Combine(Path.GetFullPath(_dir), "tls.key"), sources);
    }

    [Fact]
    public async Task Consumer_helpers_do_nothing_in_publish_mode()
    {
        var builder = DistributedApplication.CreateBuilder(new DistributedApplicationOptions
        {
            Args = ["--publisher", "manifest", "--output-path", Path.Combine(_dir, "manifest.json")],
        });
        Assert.True(builder.ExecutionContext.IsPublishMode);

        var entra = builder.AddEntraLocal("entra");
        var api = builder.AddContainer("api", "img")
            .WithEntraLocalIdentityWeb(entra, "client-1")
            .WithEntraLocalEnvironment(entra, "A", "B", "C", "D", "E", "F", "G");
        var env = await EnvAsync(api.Resource);

        Assert.DoesNotContain(env.Values, v => v.Contains("localhost"));
        Assert.DoesNotContain("AzureAd__Instance", env.Keys);
        Assert.DoesNotContain("A", env.Keys);
        Assert.DoesNotContain("E", env.Keys);
        Assert.DoesNotContain("G", env.Keys);
    }

    [Fact]
    public async Task Environment_helper_can_set_the_instance()
    {
        var builder = NewBuilder();
        var entra = builder.AddEntraLocal("entra");
        var web = builder.AddContainer("web", "img").WithEntraLocalEnvironment(entra, instanceVar: "AUTH_INSTANCE");
        Assert.Equal("https://localhost:8443/", (await EnvAsync(web.Resource))["AUTH_INSTANCE"]);
    }
}
