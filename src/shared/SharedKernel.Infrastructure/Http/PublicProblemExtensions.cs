using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace SharedKernel.Infrastructure.Http;

/// <summary>Registers and installs the opt-in public-operation Problem Details pipeline.</summary>
public static class PublicProblemExtensions
{
    /// <summary>Registers the service-owned public problem contract and the shared exception handler.</summary>
    /// <typeparam name="TContract">The service's problem contract.</typeparam>
    /// <param name="services">Host registrations.</param>
    /// <returns>The configured registrations.</returns>
    public static IServiceCollection AddPublicProblemContract<TContract>(this IServiceCollection services)
        where TContract : class, IPublicProblemContract
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton<IPublicProblemContract, TContract>();
        _ = services.AddExceptionHandler<PublicProblemExceptionHandler>();
        return services;
    }

    /// <summary>Branch-mounts empty authentication Problem Details handling for metadata-selected operations only.</summary>
    /// <param name="app">The routed application pipeline.</param>
    /// <returns>The pipeline.</returns>
    public static IApplicationBuilder UsePublicOperationStatusPages(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        return app.UseWhen(IsPublicOperation, static branch =>
        {
            _ = branch.UseStatusCodePages(async context =>
            {
                var http = context.HttpContext;
                if (http.Response.StatusCode is not (StatusCodes.Status401Unauthorized or StatusCodes.Status403Forbidden))
                {
                    return;
                }

                var contract = http.RequestServices.GetService<IPublicProblemContract>();
                if (contract?.ForEmptyStatus(http.Response.StatusCode) is { } problem)
                {
                    await problem.ExecuteAsync(http).ConfigureAwait(false);
                }
            });
        });
    }

    /// <summary>Branch-mounts exception translation for metadata-selected operations only.</summary>
    /// <param name="app">The routed application pipeline.</param>
    /// <returns>The pipeline.</returns>
    public static IApplicationBuilder UsePublicOperationExceptionHandling(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        return app.UseWhen(IsPublicOperation, static branch => _ = branch.UseExceptionHandler());
    }

    private static bool IsPublicOperation(HttpContext httpContext) =>
        httpContext.GetEndpoint()?.Metadata.GetMetadata<PublicOperationMetadata>() is not null;
}
