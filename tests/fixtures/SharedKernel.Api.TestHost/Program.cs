using SharedKernel.Infrastructure.Hosting;
using SharedKernel.Infrastructure.Http;

namespace SharedKernel.Api.TestHost;

/// <summary>WebApplicationFactory entry point for foundation verification, not a deployed service.</summary>
public static class Program
{
    /// <summary>Starts the isolated test host.</summary>
    /// <param name="args">Host arguments.</param>
    /// <returns>The host lifetime.</returns>
    public static async Task Main(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);
        builder.AddFoundationHost();
        _ = builder.Services.AddAuthorization();
        _ = builder.Services.AddSingleton<PublicProblemProbeState>();
        _ = builder.Services.AddPublicProblemContract<PublicProblemTestContract>();
        _ = builder.Services.AddFoundationApi(DiscoveredTypes.All);
        var app = builder.Build();
        await using var disposeApp = app.ConfigureAwait(false);
        var probeState = app.Services.GetRequiredService<PublicProblemProbeState>();
        _ = app.UseRouting();
        _ = app.Use(async (context, next) =>
        {
            try
            {
                await next(context).ConfigureAwait(false);
            }
            finally
            {
                if (string.Equals(context.Request.Path.Value, "/public-problem-probe", StringComparison.Ordinal)
                    && string.Equals(context.Request.Query["mode"], "cancel", StringComparison.Ordinal))
                {
                    probeState.RecordCompleted(new PublicProblemProbeState.ProbeCompletion(
                        context.Response.StatusCode,
                        context.Response.HasStarted));
                }
            }
        });
        _ = app.UsePublicOperationStatusPages();
        _ = app.UsePublicOperationExceptionHandling();
        _ = app.UseAuthorization();
        app.UseFoundationApi(exposeDocumentation: true);
        app.MapFoundationHealth();
        await app.RunAsync().ConfigureAwait(false);
    }
}
