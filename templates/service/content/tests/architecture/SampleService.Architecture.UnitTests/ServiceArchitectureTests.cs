using ArchUnitNET.Loader;
using SharedKernel.Core.Domain;
using Teck.Cloud.ArchitectureRules;
using Teck.Cloud.SampleDomain.SampleService.Application.Items.ReadModels;
using Teck.Cloud.SampleDomain.SampleService.Domain.Aggregates.SampleServiceItems;
using Teck.Cloud.SampleDomain.SampleService.Host;
using Teck.Cloud.SampleDomain.SampleService.Infrastructure.Database;
using Xunit;

namespace SampleService.Architecture.UnitTests;

/// <summary>Checks the compiled service against the shared architecture rules.</summary>
public sealed class ServiceArchitectureTests
{
    /// <summary>Enforces references, slices, handler dependencies and persistence boundaries.</summary>
    [Fact]
    public void ServiceFollowsSharedArchitecture()
    {
        var domain = typeof(SampleServiceItem).Assembly;
        var application = typeof(SampleServiceItemReadModel).Assembly;
        var infrastructure = typeof(SampleServiceWriteDbContext).Assembly;
        var host = typeof(SampleServiceHost).Assembly;
        var architecture = new ArchLoader()
            .LoadAssemblies(domain, application, infrastructure, host, typeof(BaseEntity).Assembly)
            .Build();
        SharedArchitectureRules.AssertAll(
            architecture,
            domain,
            application,
            infrastructure,
            host,
            "Teck.Cloud.SampleDomain.SampleService.Domain",
            "Teck.Cloud.SampleDomain.SampleService.Application");
        ServiceLayerRules.EndpointsShouldNotDependOnRepositories(architecture, host);
    }
}
