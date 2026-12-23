using SharedKernel.Core.Database;
using SharedKernel.Core.MultiTenancy;
using Shouldly;
using Teck.Cloud.Commerce.Licensing.Infrastructure.Database;
using Xunit;
using LicensingHostApi = Teck.Cloud.Commerce.Licensing.Host.LicensingHost;
using OrdersV2 = Teck.Cloud.Commerce.Orders.V2;

namespace Licensing.IntegrationTests;

/// <summary>Regenerates the committed Wolverine handler sources for the Licensing host in one disposable candidate copy.</summary>
/// <param name="keycloak">The shared disposable identity provider.</param>
[Collection(LicensingSuite.Name)]
public sealed class LicensingHandlerGenerationTests(CommerceKeycloakFixture keycloak)
{
    private const string HostProject = "src/services/commerce/licensing/Licensing.Host/Licensing.Host.csproj";

    private const string HostGeneratedDirectory = "src/services/commerce/licensing/Licensing.Host/Internal/Generated/";

    private const string HostReleaseWitnessDirectory = "src/services/commerce/licensing/Licensing.Host/obj/Release/";

    /// <summary>Regenerates Licensing through the locked opt-in CLI while proving the ordinary Release build survived in the same tree.</summary>
    /// <returns>The generation assertion task.</returns>
    [Fact]
    public async Task GenerateLicensingHandlers()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var root = CommerceSourceGeneration.ResolveRoot();
        var postgres = new CommercePostgresFixture(provisionDedicatedStandby: false);
        var rabbit = new CommerceRabbitMqFixture();
        var redis = new CommerceRedisFixture();
        var keys = new CommerceKeyRing();
        try
        {
            await Task.WhenAll(
                postgres.InitializeAsync().AsTask(),
                rabbit.InitializeAsync().AsTask(),
                redis.InitializeAsync().AsTask()).ConfigureAwait(true);
            var host = new CommerceGenerationHost(
                "Licensing",
                HostProject,
                AssemblyName(),
                [
                    typeof(OperationContext).FullName!,
                    typeof(ITenantDirectory).FullName!,
                    typeof(OrdersV2.Orders.OrdersClient).FullName!,
                    typeof(LicensingReadDbContext).FullName!,
                    typeof(LicensingWriteDbContext).FullName!,
                    typeof(IUnitOfWork).FullName!,
                ],
                "GetCurrentLicenseHandler",
                () => CommerceTestConfiguration.Licensing(
                    keycloak,
                    postgres,
                    rabbit,
                    redis,
                    new Uri("http://127.0.0.1:15091"),
                    new Uri("http://127.0.0.1:15092"),
                    keys.K1.KeyId,
                    keys.Initial()));
            await new CommerceSourceGeneration(root, [host]).RunAsync(cancellationToken).ConfigureAwait(true);
            var evidence = CommerceSourceGeneration.ReadValidatedEvidence(root, [host.Name]);
            var generated = evidence.Generated.ShouldHaveSingleItem();
            generated.Host.ShouldBe("Licensing");
            generated.RegistryFile.ShouldStartWith(HostGeneratedDirectory);
            generated.Files.ShouldAllBe(file => file.Path.StartsWith(HostGeneratedDirectory, StringComparison.Ordinal));
            var witness = evidence.NormalWitnesses.ShouldHaveSingleItem();
            witness.Host.ShouldBe("Licensing");
            witness.RelativePath.ShouldStartWith(HostReleaseWitnessDirectory);
        }
        finally
        {
            await CommerceFixtureCleanup.DisposeAsync(redis, rabbit, postgres).ConfigureAwait(true);
        }
    }

    private static string AssemblyName() =>
        typeof(LicensingHostApi).Assembly.GetName().Name
        ?? throw new InvalidOperationException("The Licensing host assembly has no simple name.");
}
