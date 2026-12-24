using FastEndpoints;
using Microsoft.AspNetCore.Http;
using NSwag.Generation;

namespace SharedKernel.Infrastructure.Hosting;

internal sealed class ServiceDocumentEndpoint(ServiceApi.Documents documents, IOpenApiDocumentGenerator generator) : EndpointWithoutRequest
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
        var id = Route<string>("documentName");
        if (id is null || !documents.Ids.Contains(id))
        {
            _ = await Send.NotFoundAsync(ct).ConfigureAwait(false);
            return;
        }

        var document = await generator.GenerateAsync(id).ConfigureAwait(false);
        _ = await Send.ResultAsync(Results.Text(document.ToJson(), "application/json")).ConfigureAwait(false);
    }
}
