using ArchUnitNET.Domain;
using ArchUnitNET.Loader;
using SharedKernel.Core.Domain;
using Teck.Cloud.ArchitectureRules;
using Xunit;
using InvalidServiceDomain = ArchitectureRuleFixtures.Invalid.Domain.Entities;
using ValidServiceApplication = ArchitectureRuleFixtures.Valid.Application.Sales.Features.CreateOrder.V1;
using ValidServiceDomain = ArchitectureRuleFixtures.Valid.Domain.Aggregates.Orders;

namespace SharedKernel.ArchitectureTests;

/// <summary>Exercises the reusable business-service architecture rules on compiled fixtures.</summary>
public sealed class ServiceArchitectureRuleTests
{
    private const string DomainNamespace = "ArchitectureRuleFixtures.Valid.Domain";
    private const string ApplicationNamespace = "ArchitectureRuleFixtures.Valid.Application";

    /// <summary>A four-project service following the selected layer, aggregate and slice conventions passes.</summary>
    [Fact]
    public void ValidFourProjectServicePassesSharedRules()
    {
        var domainAssembly = typeof(ValidServiceDomain.Order).Assembly;
        var applicationAssembly = typeof(ValidServiceApplication.CreateOrderCommand).Assembly;
        var infrastructureAssembly = typeof(ArchitectureRuleFixtures.Valid.Infrastructure.Database.OrderStore).Assembly;
        var hostAssembly = typeof(ArchitectureRuleFixtures.Valid.Host.ServiceComposition).Assembly;
        var architecture = LoadArchitecture(domainAssembly, applicationAssembly, infrastructureAssembly, hostAssembly);

        SharedArchitectureRules.AssertAll(
            architecture,
            domainAssembly,
            applicationAssembly,
            infrastructureAssembly,
            hostAssembly,
            DomainNamespace,
            ApplicationNamespace,
            "ArchitectureRuleFixtures.Valid.Application.Sales.EventHandlers.IntegrationEvents");
    }

    /// <summary>A compiled Domain-to-Application reference violates the inward dependency boundary.</summary>
    [Fact]
    public void DomainReferenceToApplicationIsRejected()
    {
        var domainAssembly = typeof(InvalidServiceDomain.Order).Assembly;
        var applicationAssembly = typeof(ValidServiceApplication.CreateOrderCommand).Assembly;
        var infrastructureAssembly = typeof(ArchitectureRuleFixtures.Valid.Infrastructure.Database.OrderStore).Assembly;
        var hostAssembly = typeof(ArchitectureRuleFixtures.Valid.Host.ServiceComposition).Assembly;
        var architecture = LoadArchitecture(
            domainAssembly,
            applicationAssembly,
            infrastructureAssembly,
            hostAssembly,
            typeof(ValidServiceDomain.Order).Assembly);

        var failure = Assert.ThrowsAny<Exception>(() => ServiceLayerRules.DependenciesShouldPointTowardHost(
            architecture,
            domainAssembly,
            applicationAssembly,
            infrastructureAssembly,
            hostAssembly));

        Assert.Contains(nameof(InvalidServiceDomain.Order), failure.Message, StringComparison.Ordinal);
    }

    /// <summary>An Application-to-Infrastructure dependency violates the inward application boundary.</summary>
    [Fact]
    public void ApplicationReferenceToInfrastructureIsRejected()
    {
        var domainAssembly = typeof(ValidServiceDomain.Order).Assembly;
        var applicationAssembly = typeof(InvalidServiceDomain.Order).Assembly;
        var infrastructureAssembly = typeof(ArchitectureRuleFixtures.Valid.Infrastructure.Database.OrderStore).Assembly;
        var hostAssembly = typeof(ArchitectureRuleFixtures.Valid.Host.ServiceComposition).Assembly;
        var architecture = LoadArchitecture(domainAssembly, applicationAssembly, infrastructureAssembly, hostAssembly);

        var failure = Assert.ThrowsAny<Exception>(() => ServiceLayerRules.DependenciesShouldPointTowardHost(
            architecture,
            domainAssembly,
            applicationAssembly,
            infrastructureAssembly,
            hostAssembly));

        Assert.Contains(nameof(InvalidServiceDomain.Order), failure.Message, StringComparison.Ordinal);
    }

    /// <summary>An Infrastructure-to-Host dependency violates the adapter boundary.</summary>
    [Fact]
    public void InfrastructureReferenceToHostIsRejected()
    {
        var domainAssembly = typeof(ValidServiceDomain.Order).Assembly;
        var applicationAssembly = typeof(ValidServiceApplication.CreateOrderCommand).Assembly;
        var infrastructureAssembly = typeof(InvalidServiceDomain.Order).Assembly;
        var hostAssembly = typeof(ArchitectureRuleFixtures.Valid.Host.ServiceComposition).Assembly;
        var architecture = LoadArchitecture(domainAssembly, applicationAssembly, infrastructureAssembly, hostAssembly);

        var failure = Assert.ThrowsAny<Exception>(() => ServiceLayerRules.DependenciesShouldPointTowardHost(
            architecture,
            domainAssembly,
            applicationAssembly,
            infrastructureAssembly,
            hostAssembly));

        Assert.Contains(nameof(InvalidServiceDomain.Order), failure.Message, StringComparison.Ordinal);
    }

    /// <summary>A technical Domain.Entities bucket fails the aggregate-first namespace convention.</summary>
    [Fact]
    public void AggregateRootsInTechnicalNamespaceAreRejected()
    {
        var failure = Assert.ThrowsAny<Exception>(() => AggregateNamespaceRules.TypesShouldBeGroupedByAggregate(
            typeof(InvalidServiceDomain.Order).Assembly,
            "ArchitectureRuleFixtures.Invalid.Domain"));

        Assert.Contains(nameof(InvalidServiceDomain.Order), failure.Message, StringComparison.Ordinal);
    }

    /// <summary>An external event validator outside the designated consumer area is rejected.</summary>
    [Fact]
    public void ExternalEventValidatorOutsideConsumerAreaIsRejected()
    {
        var invalidApplication = typeof(ArchitectureRuleFixtures.Invalid.Application.Sales.Queries.ExternalEventValidator).Assembly;
        var failure = Assert.ThrowsAny<Exception>(() => ApplicationSliceRules.TypesShouldFollowVerticalSlices(
            invalidApplication,
            "ArchitectureRuleFixtures.Invalid.Application",
            "ArchitectureRuleFixtures.Invalid.Application.Orders.EventHandlers.IntegrationEvents"));

        Assert.Contains("ExternalEventValidator", failure.Message, StringComparison.Ordinal);
    }

    /// <summary>A foreign non-event validator in the configured consumer area is rejected.</summary>
    [Fact]
    public void ForeignNonIntegrationEventValidatorInConsumerAreaIsRejected()
    {
        var invalidApplication = typeof(ArchitectureRuleFixtures.Invalid.Application.Sales.EventHandlers.IntegrationEvents.ForeignNonEventValidator).Assembly;
        var failure = Assert.ThrowsAny<Exception>(() => ApplicationSliceRules.TypesShouldFollowVerticalSlices(
            invalidApplication,
            "ArchitectureRuleFixtures.Invalid.Application",
            "ArchitectureRuleFixtures.Invalid.Application.Sales.EventHandlers.IntegrationEvents"));

        Assert.Contains("ForeignNonEventValidator", failure.Message, StringComparison.Ordinal);
    }

    /// <summary>A same-assembly non-command validator outside its request's slice is rejected.</summary>
    [Fact]
    public void SameAssemblyNonCommandValidatorOutsideRequestSliceIsRejected()
    {
        var invalidApplication = typeof(ArchitectureRuleFixtures.Invalid.Application.Sales.Features.OtherOrder.V1.SameAssemblyRequestValidator).Assembly;
        var failure = Assert.ThrowsAny<Exception>(() => ApplicationSliceRules.TypesShouldFollowVerticalSlices(
            invalidApplication,
            "ArchitectureRuleFixtures.Invalid.Application"));

        Assert.Contains("SameAssemblyRequestValidator", failure.Message, StringComparison.Ordinal);
    }

    /// <summary>Authored types outside a capability feature namespace fail the slice convention.</summary>
    [Fact]
    public void QueryOutsideVersionedFeatureSliceIsRejected()
    {
        var invalidApplication = typeof(ArchitectureRuleFixtures.Invalid.Application.Sales.Queries.GetOrderQuery).Assembly;
        var failure = Assert.ThrowsAny<Exception>(() => ApplicationSliceRules.TypesShouldFollowVerticalSlices(
            invalidApplication,
            "ArchitectureRuleFixtures.Invalid.Application"));

        Assert.Contains("GetOrderQuery", failure.Message, StringComparison.Ordinal);
        Assert.Contains("GetOrderHandler", failure.Message, StringComparison.Ordinal);
        Assert.Contains("JasperFx.Generated.DiscoveredEventModelsRoots", failure.Message, StringComparison.Ordinal);
    }

    private static Architecture LoadArchitecture(params System.Reflection.Assembly[] serviceAssemblies) => new ArchLoader()
        .LoadAssemblies([.. serviceAssemblies, typeof(BaseEntity).Assembly])
        .Build();
}
