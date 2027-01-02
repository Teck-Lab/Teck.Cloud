using System.Text.Json;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Shouldly;
using Teck.Cloud.AppHost;
using Teck.Cloud.AppHost.Commerce;
using Xunit;

namespace AppHost.UnitTests;

/// <summary>Verifies shared identity inputs and generated development credentials without starting containers.</summary>
public sealed class IdentityCompositionTests
{
    /// <summary>Private origins are single labels under the wildcard and cannot inject a hostname.</summary>
    [Fact]
    public void PrivateOrigins()
    {
        var preview = Preview.ForId("0123456789abcdef", Path.GetTempPath());
        preview.Id.ShouldBe("0123456789abcdef");
        preview.Identity.ShouldBe("https://auth-0123456789abcdef.dev.tecklab.dk");
        preview.Origin("admin-gateway").ShouldBe("https://admin-api-0123456789abcdef.dev.tecklab.dk");
        preview.Origin("storefront").ShouldBe("https://store-0123456789abcdef.dev.tecklab.dk");
        _ = Should.Throw<InvalidOperationException>(() => Preview.ForId("1", Path.GetTempPath()));
        _ = Should.Throw<InvalidOperationException>(() => Preview.ForId("2", Path.GetTempPath()));
        _ = Should.Throw<InvalidOperationException>(() => Preview.ForId("0123456789abc.de", Path.GetTempPath()));
        _ = Should.Throw<InvalidOperationException>(() => Preview.ForId("3", Path.GetTempPath()));
    }

    /// <summary>Preview runs trust the development certificate without legacy numbered front certificates.</summary>
    [Fact]
    public void PreviewTrustsDevelopmentCertificateWithoutLegacyFrontCertificate()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var preview = Preview.ForId("0123456789abcdef", directory.FullName);
            using var development = RunCertificates.Create(directory.FullName);
            using var payment = RunCertificates.Create(directory.FullName, development, preview);
            File.Exists(Path.Combine(directory.FullName, "preview.crt")).ShouldBeFalse();
            File.Exists(Path.Combine(directory.FullName, "preview.key")).ShouldBeFalse();
            File.ReadAllText(Path.Combine(directory.FullName, "ca.crt")).ShouldContain(development.ExportCertificatePem());
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    /// <summary>Only the interactive profile can opt out of step-up and create browser reference clients.</summary>
    /// <param name="interactive">Whether Aspire serves developers directly.</param>
    /// <param name="requireMfa">The requested staff login mode.</param>
    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void CommerceRealmLoginModes(bool interactive, bool requireMfa)
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var run = new RunSettings(directory.FullName, string.Empty, omitTrust: false, interactive, requireMfa);
            Realms.Write(directory.FullName, run);
            var expected = !interactive || requireMfa;
            using var realm = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory.FullName, "realms", "commerce-admin-realm.json")));
            var clients = realm.RootElement.GetProperty("clients").EnumerateArray().ToDictionary(
                client => client.GetProperty("clientId").GetString()!, StringComparer.Ordinal);
            clients.ContainsKey("admin-enrollment").ShouldBe(expected);
            clients["admin"].TryGetProperty("authenticationFlowBindingOverrides", out _).ShouldBe(expected);
            clients.ContainsKey("admin-scalar").ShouldBe(interactive);
            if (interactive)
            {
                var scalar = clients["admin-scalar"];
                scalar.GetProperty("publicClient").GetBoolean().ShouldBeTrue();
                scalar.TryGetProperty("secret", out _).ShouldBeFalse();
                scalar.GetProperty("attributes").GetProperty("pkce.code.challenge.method").GetString().ShouldBe("S256");
                scalar.TryGetProperty("authenticationFlowBindingOverrides", out _).ShouldBe(expected);
            }

            var staff = realm.RootElement.GetProperty("users").EnumerateArray()
                .Single(user => string.Equals(user.GetProperty("username").GetString(), "shared-staff", StringComparison.Ordinal));
            staff.GetProperty("requiredActions").GetArrayLength().ShouldBe(expected ? 1 : 0);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    /// <summary>Managed WARP previews default to password-only and opt in explicitly; the local runtime stays password-only unless requested.</summary>
    /// <param name="previewId">The dynamic preview run ID, or null for the local interactive profile.</param>
    /// <param name="setting">The interactive Commerce MFA setting, absent by default.</param>
    /// <param name="mfa">Whether Keycloak and the gateway must both require MFA.</param>
    /// <returns>The preview configuration assertions.</returns>
    [Theory]
    [InlineData("0123456789abcdef", null, false)]
    [InlineData("0123456789abcdef", "true", true)]
    [InlineData("0123456789abcdef", "false", false)]
    [InlineData(null, null, false)]
    [InlineData(null, "true", true)]
    public async Task PreviewStaffLogin(string? previewId, string? setting, bool mfa)
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var builder = DistributedApplication.CreateBuilder(new DistributedApplicationOptions
            {
                ProjectDirectory = Path.Combine(FindRepository(), "src", "aspire", "Teck.Cloud.AppHost"),
                DisableDashboard = true,
            });
            builder.Configuration["Commerce:RequireMfa"] = setting;
            var preview = previewId is null ? null : Preview.ForId(previewId, directory.FullName);
            _ = directory.CreateSubdirectory("keycloak");
            _ = directory.CreateSubdirectory("postgres");
            var run = CommerceDevelopment.ConfigureResources(builder, directory.FullName, preview);
            run.RequireMfa.ShouldBe(mfa);
            run.Resolve((_, _) => 12345);
            run.Tenants.Add("shared", Guid.NewGuid());
            run.Tenants.Add("dedicated", Guid.NewGuid());
            run.Configure();

            var keycloak = builder.Resources.Single(resource => string.Equals(resource.Name, "keycloak", StringComparison.Ordinal));
            var image = keycloak.Annotations.OfType<ContainerImageAnnotation>().ShouldHaveSingleItem();
            image.Tag.ShouldBe(preview is null ? "26.8.4-dhi-theme-local" : "26.8.4-dhi-theme-local-preview-" + preview.Id);

            var ct = TestContext.Current.CancellationToken;
            var file = Path.Combine(directory.FullName, "realms", "commerce-admin-realm.json");
            using var realm = JsonDocument.Parse(await File.ReadAllTextAsync(file, ct).ConfigureAwait(true));
            var clients = realm.RootElement.GetProperty("clients").EnumerateArray().ToDictionary(
                client => client.GetProperty("clientId").GetString()!, StringComparer.Ordinal);
            clients.ContainsKey("admin-enrollment").ShouldBe(mfa);
            clients["admin"].TryGetProperty("authenticationFlowBindingOverrides", out _).ShouldBe(mfa);
            clients["admin"].GetProperty("attributes").TryGetProperty("minimum.acr.value", out _).ShouldBe(mfa);
            var users = realm.RootElement.GetProperty("users").EnumerateArray().ToDictionary(
                user => user.GetProperty("username").GetString()!, StringComparer.Ordinal);
            foreach (var user in new[] { "shared-staff", "dedicated-staff", "shared-reader", "dedicated-reader" })
            {
                users[user].GetProperty("requiredActions").GetArrayLength().ShouldBe(mfa ? 1 : 0);
            }

            var admin = await GatewayEnvironmentAsync(builder, "admin-gateway").ConfigureAwait(true);
            admin["Commerce__Identity__ServerUrl"].ShouldBe(preview?.Identity ?? run.Keycloak);
            if (preview is not null)
            {
                admin["Commerce__Identity__IsolatedPreview"].ShouldBe("true");
            }
            else
            {
                admin.ContainsKey("Commerce__Identity__IsolatedPreview").ShouldBeFalse();
            }

            admin.GetValueOrDefault("Commerce__Identity__LocalPasswordSignIn").ShouldBe(mfa ? null : "true");
            var customer = await GatewayEnvironmentAsync(builder, "customer-gateway").ConfigureAwait(true);
            customer.ContainsKey("Commerce__Identity__LocalPasswordSignIn").ShouldBeFalse();
            customer.ContainsKey("Commerce__Identity__IsolatedPreview").ShouldBeFalse();
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    /// <summary>Aspire uses the exact integration-test image and secret parameter references.</summary>
    [Fact]
    public void SharedPinAndGeneratedGatewayCredentialsAreUsed()
    {
        var repository = FindRepository();
        var project = Path.Combine(repository, "src", "aspire", "Teck.Cloud.AppHost");
        var builder = DistributedApplication.CreateBuilder(new DistributedApplicationOptions
        {
            ProjectDirectory = project,
            DisableDashboard = true,
        });
        builder.AddFoundationServices();
        var resource = builder.Resources.Single(item => string.Equals(item.Name, "keycloak", StringComparison.Ordinal));
        var image = resource.Annotations.OfType<ContainerImageAnnotation>().ShouldHaveSingleItem();
        using var runtime = JsonDocument.Parse(File.ReadAllText(Path.Combine(project, "Identity", "runtime.json")));
        image.Image.ShouldBe(runtime.RootElement.GetProperty("image").GetString());
        runtime.RootElement.GetProperty("baseImage").GetString().ShouldNotBeNull().ShouldContain("@sha256:", Case.Sensitive);
        runtime.RootElement.GetProperty("optimized").GetBoolean().ShouldBeTrue();
        _ = resource.Annotations.OfType<DockerfileBuildAnnotation>().ShouldHaveSingleItem();
        var import = resource.Annotations.OfType<ContainerFileSystemCallbackAnnotation>()
            .Single(item => string.Equals(item.DestinationPath, "/usr/share/keycloak/data/import", StringComparison.Ordinal));
        import.DefaultOwner.ShouldBe(65532);
        var database = builder.Resources.OfType<PostgresDatabaseResource>().Single(item => string.Equals(item.Name, "keycloak-db", StringComparison.Ordinal));
        database.DatabaseName.ShouldBe("keycloak");
        image.Registry.ShouldBeNull();
        image.Tag.ShouldBeNull();
        foreach (var name in new[] { "keycloak-customer-gateway-secret", "keycloak-admin-gateway-secret" })
        {
            var parameter = builder.Resources.OfType<ParameterResource>().Single(item => string.Equals(item.Name, name, StringComparison.Ordinal));
            parameter.Secret.ShouldBeTrue();
            var generated = parameter.Default.ShouldBeOfType<GenerateParameterDefault>();
            generated.MinLength.ShouldBe(48);
        }
    }

    /// <summary>Local startup provisions both edges without granting any permissions by default.</summary>
    [Fact]
    public void LocalRealmImportsEnforcingOrdersPermissions()
    {
        var root = Path.Combine(FindRepository(), "src", "aspire", "Teck.Cloud.AppHost", "Identity");
        using var realm = JsonDocument.Parse(LocalIdentityRealm.Create(root));
        var clients = realm.RootElement.GetProperty("clients").EnumerateArray();
        var orders = clients.Single(client => string.Equals(client.GetProperty("clientId").GetString(), "commerce-orders-http", StringComparison.Ordinal));
        orders.GetProperty("publicClient").GetBoolean().ShouldBeFalse();
        orders.GetProperty("serviceAccountsEnabled").GetBoolean().ShouldBeTrue();
        orders.GetProperty("authorizationServicesEnabled").GetBoolean().ShouldBeTrue();
        var settings = orders.GetProperty("authorizationSettings");
        settings.GetProperty("policyEnforcementMode").GetString().ShouldBe("ENFORCING");
        Names(settings.GetProperty("scopes")).ShouldBe(["create", "decide", "read", "record", "update"]);
        Names(settings.GetProperty("resources")).ShouldBe(["admin-orders", "basket", "catalog", "orders", "placement-evidence"]);

        var roles = realm.RootElement.GetProperty("roles");
        string[] expected = ["CommerceOrdersDecide", "CommerceOrdersRead", "CommercePlacementRecord", "commerce.customer"];
        Names(roles.GetProperty("realm")).ShouldBe(expected);
        Names(roles.GetProperty("client").GetProperty("commerce-orders-http")).ShouldBe(expected);
        var policies = settings.GetProperty("policies").EnumerateArray();
        policies.Count(item => string.Equals(item.GetProperty("type").GetString(), "role", StringComparison.Ordinal)).ShouldBe(4);
        policies.Count(item => string.Equals(item.GetProperty("type").GetString(), "scope", StringComparison.Ordinal)).ShouldBe(8);
        policies.Count().ShouldBe(12);

        static string[] Names(JsonElement items)
        {
            return [.. items.EnumerateArray().Select(item => item.GetProperty("name").GetString()!).Order(StringComparer.Ordinal)];
        }
    }

    /// <summary>The development broker uses an account that can connect through Aspire's mapped port.</summary>
    /// <returns>The parameter resolution task.</returns>
    [Fact]
    public async Task BrokerUsesDedicatedUserAndSecretPassword()
    {
        var builder = DistributedApplication.CreateBuilder(new DistributedApplicationOptions
        {
            ProjectDirectory = Path.Combine(FindRepository(), "src", "aspire", "Teck.Cloud.AppHost"),
            DisableDashboard = true,
        });
        builder.AddFoundationServices();
        var broker = builder.Resources.OfType<RabbitMQServerResource>().ShouldHaveSingleItem();
        (await broker.UserNameReference.GetValueAsync(TestContext.Current.CancellationToken).ConfigureAwait(true)).ShouldBe("teck");
        broker.PasswordParameter.Secret.ShouldBeTrue();
        _ = broker.PasswordParameter.Default.ShouldNotBeNull();
    }

    /// <summary>Administrative tokens remain short-lived after the BFF's MFA boundary.</summary>
    /// <param name="clientId">The public login or confidential exchange client.</param>
    [Theory]
    [InlineData("teck-admin")]
    [InlineData("admin-gateway")]
    public void AdministrativeAccessTokensHaveBoundedLifetime(string clientId)
    {
        using var realm = JsonDocument.Parse(LocalIdentityRealm.Create(Path.Combine(FindRepository(), "src", "aspire", "Teck.Cloud.AppHost", "Identity")));
        var client = realm.RootElement.GetProperty("clients").EnumerateArray().Single(item => string.Equals(item.GetProperty("clientId").GetString(), clientId, StringComparison.Ordinal));
        client.GetProperty("attributes").GetProperty("access.token.lifespan").GetString().ShouldBe("60");
    }

    /// <summary>Both developer UIs and their gateway/service dependencies belong to one application.</summary>
    [Fact]
    public void CommerceDevelopmentRegistersBothJourneys()
    {
        var builder = DistributedApplication.CreateBuilder(new DistributedApplicationOptions
        {
            ProjectDirectory = Path.Combine(FindRepository(), "src", "aspire", "Teck.Cloud.AppHost"),
            DisableDashboard = true,
        });
        builder.AddCommerceApplications(builder.AddFoundationRedisSentinel());
        var names = builder.Resources.Select(resource => resource.Name).ToArray();
        foreach (var name in new[] { "orders", "licensing", "customer-gateway", "admin-gateway", "storefront", "admin" })
        {
            names.ShouldContain(name, StringComparer.Ordinal);
        }

        foreach (var name in new[] { "storefront", "admin", "orders", "licensing" })
        {
            names.ShouldContain(name + "-migrate", StringComparer.Ordinal);
        }

        names.ShouldNotContain("storefront-repeat", StringComparer.Ordinal);
        names.ShouldNotContain("admin-repeat", StringComparer.Ordinal);
    }

    private static async Task<Dictionary<string, object>> GatewayEnvironmentAsync(IDistributedApplicationBuilder builder, string name)
    {
        // Capture the configured values without resolving ports from running containers.
        var resource = builder.Resources.OfType<IResourceWithEnvironment>().Single(r => string.Equals(r.Name, name, StringComparison.Ordinal));
        var values = new Dictionary<string, object>(StringComparer.Ordinal);
        var context = new EnvironmentCallbackContext(builder.ExecutionContext, resource, values, TestContext.Current.CancellationToken);
        foreach (var annotation in resource.Annotations.OfType<EnvironmentCallbackAnnotation>())
        {
            await annotation.Callback(context).ConfigureAwait(true);
        }

        return values;
    }

    private static string FindRepository()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Directory.Packages.props")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Repository root was not found.");
    }
}
