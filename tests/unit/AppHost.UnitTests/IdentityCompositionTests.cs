using System.Text.Json;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Shouldly;
using Teck.Cloud.AppHost;
using Xunit;

namespace AppHost.UnitTests;

/// <summary>Verifies shared identity inputs and generated development credentials without starting containers.</summary>
public sealed class IdentityCompositionTests
{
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
