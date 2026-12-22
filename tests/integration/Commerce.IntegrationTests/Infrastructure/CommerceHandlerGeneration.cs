using SharedKernel.Core.Database;
using SharedKernel.Core.MultiTenancy;
using Teck.Cloud.Commerce.Licensing.Infrastructure.Database;
using Teck.Cloud.Commerce.Orders.Infrastructure.Database;

namespace Commerce.IntegrationTests.Infrastructure;

/// <summary>
/// Regenerates both commerce host handler trees inside one disposable candidate copy and proves the
/// ordinary Release build was already present and stayed untouched while the opt-in children ran.
/// </summary>
/// <remarks>
/// The reusable source-generation and comparison logic lives in
/// <see cref="CommerceSourceGeneration"/> without any service Host or Infrastructure reference; this
/// monolith adapter only supplies the app-owned host descriptors and stack-derived arguments.
/// </remarks>
internal sealed class CommerceHandlerGeneration
{
    private const string RootVariable = "TECK_COMMERCE_CODEGEN_ROOT";

    private const string OrdersHostProject = "src/services/commerce/orders/Orders.Host/Orders.Host.csproj";

    private const string LicensingHostProject = "src/services/commerce/licensing/Licensing.Host/Licensing.Host.csproj";

    private readonly string _root;

    private readonly CommerceStack _stack;

    internal CommerceHandlerGeneration(string root, CommerceStack stack)
    {
        _root = root;
        _stack = stack;
    }

    internal static string ResolveRoot()
    {
        var root = CommerceSourceGeneration.ResolveRoot();
        foreach (var relative in new[] { OrdersHostProject, LicensingHostProject })
        {
            if (!File.Exists(Path.Combine(root, relative)))
            {
                throw new InvalidOperationException(RootVariable + " does not contain the host project '" + relative + "'.");
            }
        }

        return root;
    }

    internal Task RunAsync(CancellationToken cancellationToken)
    {
        var stack = _stack;
        var hosts = new CommerceGenerationHost[]
        {
            new(
                "Orders",
                OrdersHostProject,
                HostAssemblyName(typeof(Teck.Cloud.Commerce.Orders.Host.OrdersHost), "Orders"),
                [
                    typeof(OperationContext).FullName!,
                    typeof(ITenantDirectory).FullName!,
                    typeof(OrdersReadDbContext).FullName!,
                    typeof(OrdersWriteDbContext).FullName!,
                    typeof(IUnitOfWork).FullName!,
                ],
                "CheckCurrentEntitlementHandler",
                () => CommerceTestConfiguration.Orders(
                    stack.Keycloak,
                    stack.Postgres,
                    stack.Rabbit,
                    stack.Redis,
                    stack.Stripe,
                    stack.OrdersAddress,
                    stack.OrdersHttpAddress,
                    stack.LicensingAddress)),
            new(
                "Licensing",
                LicensingHostProject,
                HostAssemblyName(typeof(Teck.Cloud.Commerce.Licensing.Host.LicensingHost), "Licensing"),
                [
                    typeof(OperationContext).FullName!,
                    typeof(ITenantDirectory).FullName!,
                    typeof(Teck.Cloud.Commerce.Orders.V2.Orders.OrdersClient).FullName!,
                    typeof(LicensingReadDbContext).FullName!,
                    typeof(LicensingWriteDbContext).FullName!,
                    typeof(IUnitOfWork).FullName!,
                ],
                "GetCurrentLicenseHandler",
                () => CommerceTestConfiguration.Licensing(
                    stack.Keycloak,
                    stack.Postgres,
                    stack.Rabbit,
                    stack.Redis,
                    stack.LicensingAddress,
                    stack.OrdersAddress,
                    stack.KeyRing.K1.KeyId,
                    stack.KeyRing.Initial())),
        };
        return new CommerceSourceGeneration(_root, hosts).RunAsync(cancellationToken);
    }

    private static string HostAssemblyName(Type hostType, string name) =>
        hostType.Assembly.GetName().Name
        ?? throw new InvalidOperationException("The " + name + " host assembly has no simple name.");
}
