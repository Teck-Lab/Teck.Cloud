using Microsoft.Extensions.DependencyInjection;
using ServiceScan.SourceGenerator;
using Teck.Cloud.SampleDomain.SampleService.Application.Items;

namespace Teck.Cloud.SampleDomain.SampleService.Application;

/// <summary>Generated application-service registrations; handlers are discovered by Wolverine.</summary>
public static partial class DependencyInjection
{
    /// <summary>Registers application helpers and policies.</summary>
    /// <param name="services">Host registrations.</param>
    /// <returns>The configured registrations.</returns>
    public static IServiceCollection AddSampleServiceApplication(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        return services.AddGeneratedSampleServiceApplicationServices();
    }

    [GenerateServiceRegistrations(
        FromAssemblyOf = typeof(SampleServiceItemPolicy),
        AssignableTo = typeof(SampleServiceItemPolicy),
        TypeNameFilter = "Teck.Cloud.SampleDomain.SampleService.Application.Items.SampleServiceItemPolicy",
        Lifetime = ServiceLifetime.Singleton,
        AsSelf = true)]
    private static partial IServiceCollection AddGeneratedSampleServiceApplicationServices(this IServiceCollection services);
}
