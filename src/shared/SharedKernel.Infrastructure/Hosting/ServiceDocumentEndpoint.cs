using FastEndpoints;
using Microsoft.AspNetCore.Http;
using NSwag.Generation;

namespace SharedKernel.Infrastructure.Hosting;

internal sealed class ServiceDocumentEndpoint(ServiceApi.DocumentIdentity identity, IOpenApiDocumentGenerator generator) : EndpointWithoutRequest
{
    /// <inheritdoc/>
    public override void Configure()
    {
        Get("/openapi/{documentName}.json");
        DontVersion();
        AllowAnonymous();
        Options(builder => builder.ExcludeFromDescription());
    }

    /// <inheritdoc/>
    public override async Task HandleAsync(CancellationToken ct)
    {
        if (!string.Equals(Route<string>("documentName"), identity.Id, StringComparison.Ordinal))
        {
            _ = await Send.NotFoundAsync(ct).ConfigureAwait(false);
            return;
        }

        var document = await generator.GenerateAsync(identity.Id).ConfigureAwait(false);
        _ = await Send.ResultAsync(Results.Text(document.ToJson(), "application/json")).ConfigureAwait(false);
    }
}
