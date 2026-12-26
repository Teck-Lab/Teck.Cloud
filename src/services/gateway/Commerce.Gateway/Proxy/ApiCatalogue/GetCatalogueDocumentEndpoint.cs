using FastEndpoints;
using Microsoft.AspNetCore.Http;

namespace Teck.Cloud.Commerce.Gateway.Proxy.ApiCatalogue;

internal sealed class GetCatalogueDocumentEndpoint(ApiCatalogueEndpointGuard guard) : EndpointWithoutRequest
{
    /// <inheritdoc/>
    public override void Configure()
    {
        Get(ApiCatalogueContracts.OpenApiRoutePattern);
        DontVersion();
        AllowAnonymous();
        Options(builder => builder.ExcludeFromDescription());
    }

    /// <inheritdoc/>
    public override Task HandleAsync(CancellationToken ct)
    {
        // The listener guard authenticates before dispatch and owns the exact cached response.
        HttpContext.MarkResponseStart();
        return guard.HandleDocumentAsync(HttpContext, Route<string>("documentName")!);
    }
}
