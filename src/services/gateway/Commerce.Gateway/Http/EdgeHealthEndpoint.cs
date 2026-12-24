using FastEndpoints;
using Microsoft.AspNetCore.Http;

namespace Teck.Cloud.Commerce.Gateway.Http;

internal sealed class EdgeHealthEndpoint : EndpointWithoutRequest
{
    /// <inheritdoc/>
    public override void Configure()
    {
        Get("/health/live", "/health/startup", "/health/ready");
        DontVersion();
        AllowAnonymous();
        Options(builder => builder.ExcludeFromDescription());
    }

    /// <inheritdoc/>
    public override async Task HandleAsync(CancellationToken ct)
    {
        var path = HttpContext.Request.Path;
        var state = "ready";
        if (path.StartsWithSegments("/health/live", StringComparison.OrdinalIgnoreCase))
        {
            state = "live";
        }
        else if (path.StartsWithSegments("/health/startup", StringComparison.OrdinalIgnoreCase))
        {
            state = "started";
        }

        _ = await Send.ResultAsync(Results.Text(state)).ConfigureAwait(false);
    }
}
