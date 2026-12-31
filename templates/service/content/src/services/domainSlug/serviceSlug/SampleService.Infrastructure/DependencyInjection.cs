using Microsoft.Extensions.DependencyInjection;
using ServiceScan.SourceGenerator;
using Teck.Cloud.SampleDomain.SampleService.Infrastructure.Database;
using Teck.Cloud.SampleDomain.SampleService.Infrastructure.Items;

namespace Teck.Cloud.SampleDomain.SampleService.Infrastructure;

/// <summary>Generated infrastructure-service registrations with explicit persistence wiring.</summary>
public static partial class DependencyInjection
{
    /// <summary>Registers persistence contexts and conventional infrastructure services.</summary>
    /// <param name="services">Host registrations.</param>
    /// <param name="write">The writable database connection string.</param>
    /// <param name="read">The optional replica connection string.</param>
    /// <returns>The configured registrations.</returns>
    public static IServiceCollection AddSampleServiceInfrastructure(this IServiceCollection services, string write, string? read)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddSampleServicePersistence(write, read);
        return services.AddGeneratedSampleServiceInfrastructureServices();
    }

    [GenerateServiceRegistrations(
        FromAssemblyOf = typeof(SampleServiceItemStore),
        AssignableTo = typeof(SampleServiceItemStore),
        TypeNameFilter = "Teck.Cloud.SampleDomain.SampleService.Infrastructure.Items.SampleServiceItemStore",
        Lifetime = ServiceLifetime.Scoped,
        AsSelf = true)]
    private static partial IServiceCollection AddGeneratedSampleServiceInfrastructureServices(this IServiceCollection services);
}
