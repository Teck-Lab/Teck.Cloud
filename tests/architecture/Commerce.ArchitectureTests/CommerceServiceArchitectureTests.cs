using ArchUnitNET.Domain;
using ArchUnitNET.Loader;
using ArchUnitNET.xUnitV3;
using Microsoft.AspNetCore.Builder;
using SharedKernel.Core.Domain;
using Teck.Cloud.ArchitectureRules;
using Xunit;
using static ArchUnitNET.Fluent.ArchRuleDefinition;

namespace Commerce.ArchitectureTests;

/// <summary>Applies the shared four-project business-service rules to the commerce services.</summary>
public sealed class CommerceServiceArchitectureTests
{
    private static readonly Architecture OrdersArchitecture = new ArchLoader()
        .LoadAssemblies([.. CommerceAssemblies.OrdersLayers, typeof(BaseEntity).Assembly])
        .Build();

    private static readonly Architecture LicensingArchitecture = new ArchLoader()
        .LoadAssemblies([.. CommerceAssemblies.LicensingLayers, typeof(BaseEntity).Assembly])
        .Build();

    /// <summary>All custom HTTP handlers belong in FastEndpoints, including probes and private routes.</summary>
    [Fact]
    public void CommerceHostsDoNotMapMinimalApiHandlers()
    {
        var hosts = new ArchLoader()
            .LoadAssemblies([
                typeof(EndpointRouteBuilderExtensions).Assembly,
                .. CommerceAssemblies.OrdersLayers,
                .. CommerceAssemblies.LicensingLayers,
                .. CommerceAssemblies.Gateways,
                typeof(SharedKernel.Infrastructure.Hosting.ServiceApi).Assembly,
            ])
            .Build();

        Types().That().DoNotResideInAssembly(typeof(EndpointRouteBuilderExtensions).Assembly)
            .Should().NotDependOnAny(typeof(EndpointRouteBuilderExtensions)).Check(hosts);
    }

    /// <summary>Orders keeps the Domain/Application/Infrastructure/Host direction and slice conventions.</summary>
    [Fact]
    public void OrdersFollowsSharedServiceArchitecture()
    {
        SharedArchitectureRules.AssertAll(
            OrdersArchitecture,
            CommerceAssemblies.OrdersDomain,
            CommerceAssemblies.OrdersApplication,
            CommerceAssemblies.OrdersInfrastructure,
            CommerceAssemblies.OrdersHost,
            CommerceAssemblies.OrdersNamespace + ".Domain",
            CommerceAssemblies.OrdersNamespace + ".Application",
            CommerceAssemblies.OrdersNamespace + ".Application.Orders.EventHandlers.IntegrationEvents");
        ServiceLayerRules.EndpointsShouldNotDependOnRepositories(OrdersArchitecture, CommerceAssemblies.OrdersHost);
    }

    /// <summary>Licensing keeps the Domain/Application/Infrastructure/Host direction and slice conventions.</summary>
    [Fact]
    public void LicensingFollowsSharedServiceArchitecture()
    {
        SharedArchitectureRules.AssertAll(
            LicensingArchitecture,
            CommerceAssemblies.LicensingDomain,
            CommerceAssemblies.LicensingApplication,
            CommerceAssemblies.LicensingInfrastructure,
            CommerceAssemblies.LicensingHost,
            CommerceAssemblies.LicensingNamespace + ".Domain",
            CommerceAssemblies.LicensingNamespace + ".Application");
        ServiceLayerRules.EndpointsShouldNotDependOnRepositories(LicensingArchitecture, CommerceAssemblies.LicensingHost);
    }
}
