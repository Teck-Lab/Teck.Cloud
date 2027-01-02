using System.Globalization;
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
        if (string.Equals(id, "index", StringComparison.Ordinal))
        {
            var entries = new List<ApiDocument>();
            foreach (var entry in documents.Publications)
            {
                var published = await generator.GenerateAsync(entry.Name).ConfigureAwait(false);
                if (HasReleasePath(published.Paths.Keys, entry.Name))
                {
                    entries.Add(entry);
                }
            }

            _ = await Send.ResultAsync(Results.Json(entries)).ConfigureAwait(false);
            return;
        }

        if (id is null || !documents.Ids.Contains(id))
        {
            _ = await Send.NotFoundAsync(ct).ConfigureAwait(false);
            return;
        }

        var document = await generator.GenerateAsync(id).ConfigureAwait(false);
        _ = await Send.ResultAsync(Results.Text(document.ToJson(), "application/json")).ConfigureAwait(false);
    }

    private static bool HasReleasePath(IEnumerable<string> paths, string publicationName)
    {
        var marker = publicationName.LastIndexOf("-v", StringComparison.Ordinal);
        if (marker <= 0
            || !int.TryParse(publicationName.AsSpan(marker + 2), NumberStyles.None, CultureInfo.InvariantCulture, out var major)
            || major <= 0)
        {
            return false;
        }

        foreach (var path in paths)
        {
            if (TryReadPathVersion(path, out var version) && version == major)
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryReadPathVersion(string path, out int version)
    {
        version = 0;
        if (path.Length < 4 || path[0] != '/' || path[1] != 'v')
        {
            return false;
        }

        var separator = path.AsSpan(2).IndexOf('/');
        return separator > 0
            && int.TryParse(path.AsSpan(2, separator), NumberStyles.None, CultureInfo.InvariantCulture, out version)
            && version > 0;
    }
}
