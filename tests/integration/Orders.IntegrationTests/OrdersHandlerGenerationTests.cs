using SharedKernel.Core.Database;
using SharedKernel.Core.MultiTenancy;
using Shouldly;
using Teck.Cloud.Commerce.Orders.Infrastructure.Database;
using Xunit;
using OrdersHostApi = Teck.Cloud.Commerce.Orders.Host.OrdersHost;

namespace Orders.IntegrationTests;

/// <summary>Regenerates the committed Wolverine handler sources for the Orders host in one disposable candidate copy.</summary>
/// <param name="keycloak">The shared disposable identity provider.</param>
[Collection(OrdersSuite.Name)]
public sealed class OrdersHandlerGenerationTests(CommerceKeycloakFixture keycloak)
{
    private const string HostProject = "src/services/commerce/orders/Orders.Host/Orders.Host.csproj";

    /// <summary>Regenerates Orders through the locked opt-in CLI while proving the ordinary Release build survived in the same tree.</summary>
    /// <returns>The generation assertion task.</returns>
    [Fact]
    public async Task GenerateOrdersHandlers()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var root = CommerceSourceGeneration.ResolveRoot();
        var postgres = new CommercePostgresFixture();
        var rabbit = new CommerceRabbitMqFixture();
        var redis = new CommerceRedisFixture();
        var stripe = new StripeProviderFixture();
        try
        {
            await Task.WhenAll(
                postgres.InitializeAsync().AsTask(),
                rabbit.InitializeAsync().AsTask(),
                redis.InitializeAsync().AsTask(),
                stripe.InitializeAsync().AsTask()).ConfigureAwait(true);
            var host = new CommerceGenerationHost(
                "Orders",
                HostProject,
                AssemblyName(),
                [
                    typeof(OperationContext).FullName!,
                    typeof(ITenantDirectory).FullName!,
                    typeof(OrdersReadDbContext).FullName!,
                    typeof(OrdersWriteDbContext).FullName!,
                    typeof(IUnitOfWork).FullName!,
                ],
                "CheckCurrentEntitlementHandler",
                () => CommerceTestConfiguration.Orders(
                    keycloak,
                    postgres,
                    rabbit,
                    redis,
                    stripe,
                    new Uri("http://127.0.0.1:15081"),
                    new Uri("http://127.0.0.1:15082"),
                    new Uri("http://127.0.0.1:15083")));
            await new CommerceSourceGeneration(root, [host]).RunAsync(cancellationToken).ConfigureAwait(true);
            var evidence = Path.Combine(root, ".artifacts", "commerce-handler-generation", "evidence.json");
            File.Exists(evidence).ShouldBeTrue();
            new FileInfo(evidence).Length.ShouldBeGreaterThan(0);
        }
        finally
        {
            await CommerceFixtureCleanup.DisposeAsync(stripe, redis, rabbit, postgres).ConfigureAwait(true);
        }
    }

    private static string AssemblyName() =>
        typeof(OrdersHostApi).Assembly.GetName().Name
        ?? throw new InvalidOperationException("The Orders host assembly has no simple name.");
}
