using Microsoft.AspNetCore.Http;
using Microsoft.Net.Http.Headers;
using Teck.Cloud.Commerce.Gateway.Errors;
using Teck.Cloud.Commerce.Gateway.Http;

namespace Teck.Cloud.Commerce.Gateway.Proxy.ApiCatalogue;

/// <summary>Admits only the allowlisted catalogue paths, methods, host and Basic credential.</summary>
internal sealed class ApiCatalogueEndpointGuard
{
    private const string DocumentPrefix = "/openapi/";
    private const string DocumentSuffix = ".json";
    private const string JsonMediaType = "application/json";

    private static readonly string[] ScalarAssets =
    [
        ApiCatalogueContracts.ScalarPath + "/scalar.js",
        ApiCatalogueContracts.ScalarPath + "/scalar.aspnetcore.js",
        ApiCatalogueContracts.ScalarPath + "/favicon.svg",
    ];

    private readonly ApiCatalogueOptionsProvider _options;
    private readonly ApiCatalogueStore _store;
    private readonly ApiCatalogueEndpointRuntime _runtime;
    private readonly ApiCatalogueBasicAuthentication _authentication;

    /// <summary>Initializes a new instance of the <see cref="ApiCatalogueEndpointGuard"/> class.</summary>
    /// <param name="options">The live settings provider.</param>
    /// <param name="store">The gateway-owned document cache.</param>
    /// <param name="runtime">The bound loopback host state.</param>
    /// <param name="authentication">The prehashed Basic credential verifier.</param>
    public ApiCatalogueEndpointGuard(
        ApiCatalogueOptionsProvider options,
        ApiCatalogueStore store,
        ApiCatalogueEndpointRuntime runtime,
        ApiCatalogueBasicAuthentication authentication)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(authentication);
        _options = options;
        _store = store;
        _runtime = runtime;
        _authentication = authentication;
    }

    /// <summary>Runs the entire catalogue admission decision before any endpoint can execute.</summary>
    /// <param name="context">The catalogue request.</param>
    /// <param name="next">The Scalar endpoint pipeline.</param>
    /// <returns>The request task.</returns>
    internal async Task InvokeAsync(HttpContext context, RequestDelegate next)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);
        if (!_options.Current.Enabled
            || !_runtime.IsAllowedConnection(context.Connection)
            || !_runtime.IsAllowedHost(context.Request.Headers[HeaderNames.Host]))
        {
            await NotFoundAsync(context).ConfigureAwait(false);
            return;
        }

        var path = context.Request.Path.Value ?? string.Empty;
        if (TryMatchDocument(path, out _))
        {
            if (!IsGet(context.Request.Method))
            {
                await MethodNotAllowedAsync(context).ConfigureAwait(false);
                return;
            }

            if (!_authentication.IsAuthenticated(context.Request))
            {
                await UnauthorizedAsync(context).ConfigureAwait(false);
                return;
            }

            await next(context).ConfigureAwait(false);
            return;
        }

        if (IsScalarUi(path) || IsScalarAsset(path))
        {
            await HandleScalarAsync(context, path, next).ConfigureAwait(false);
            return;
        }

        await NotFoundAsync(context).ConfigureAwait(false);
    }

    /// <summary>Serves one authenticated document from the private listener endpoint.</summary>
    /// <param name="context">The admitted catalogue request.</param>
    /// <param name="documentId">The route-selected document identity.</param>
    /// <returns>The response task.</returns>
    internal async Task HandleDocumentAsync(HttpContext context, string documentId)
    {
        if (!_options.TryGetDocument(documentId, out var binding))
        {
            _store.Evict(documentId);
            await NotFoundAsync(context).ConfigureAwait(false);
            return;
        }

        var result = await _store.GetAsync(binding, context.RequestAborted).ConfigureAwait(false);
        if (result.Kind == ApiCatalogueDocumentResultKind.NotFound)
        {
            _store.Evict(documentId);
            await NotFoundAsync(context).ConfigureAwait(false);
            return;
        }

        if (result.Kind == ApiCatalogueDocumentResultKind.Unavailable)
        {
            await CommerceHttpResults.WriteProblemAsync(context, CommerceProblemFactory.DependencyUnavailable())
                .ConfigureAwait(false);
            return;
        }

        await WriteDocumentAsync(context, result).ConfigureAwait(false);
    }

    private static bool IsGet(string method) =>
        string.Equals(method, HttpMethods.Get, StringComparison.Ordinal);

    private static bool TryMatchDocument(string path, out string documentId)
    {
        documentId = string.Empty;
        if (!path.StartsWith(DocumentPrefix, StringComparison.Ordinal)
            || !path.EndsWith(DocumentSuffix, StringComparison.Ordinal))
        {
            return false;
        }

        var length = path.Length - DocumentPrefix.Length - DocumentSuffix.Length;
        if (length is < 1 or > 64)
        {
            return false;
        }

        var id = path.AsSpan(DocumentPrefix.Length, length);
        if (id[0] == '-' || id[^1] == '-')
        {
            return false;
        }

        foreach (var character in id)
        {
            if (!char.IsAsciiLetterLower(character) && !char.IsAsciiDigit(character) && character != '-')
            {
                return false;
            }
        }

        documentId = id.ToString();
        return true;
    }

    private static bool IsScalarUi(string path) =>
        string.Equals(path, ApiCatalogueContracts.ScalarPath, StringComparison.Ordinal)
        || string.Equals(path, ApiCatalogueContracts.ScalarTrailingSlashPath, StringComparison.Ordinal);

    private static bool IsScalarAsset(string path) => ScalarAssets.Contains(path, StringComparer.Ordinal);

    private static Task NotFoundAsync(HttpContext context)
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        context.Response.ContentLength = 0;
        context.Response.Headers[HeaderNames.CacheControl] = "no-store";
        return Task.CompletedTask;
    }

    private static Task MethodNotAllowedAsync(HttpContext context)
    {
        context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
        context.Response.Headers[HeaderNames.Allow] = HttpMethods.Get;
        context.Response.ContentLength = 0;
        context.Response.Headers[HeaderNames.CacheControl] = "no-store";
        return Task.CompletedTask;
    }

    private static Task UnauthorizedAsync(HttpContext context)
    {
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        context.Response.Headers[HeaderNames.WWWAuthenticate] = ApiCatalogueContracts.BasicChallenge;
        context.Response.ContentLength = 0;
        context.Response.Headers[HeaderNames.CacheControl] = "no-store";
        return Task.CompletedTask;
    }

    private static async Task WriteDocumentAsync(HttpContext context, ApiCatalogueDocumentResult result)
    {
        var bytes = result.Bytes!;
        var response = context.Response;
        response.StatusCode = StatusCodes.Status200OK;
        response.ContentType = JsonMediaType;
        response.ContentLength = bytes.Length;
        response.Headers[HeaderNames.CacheControl] = "no-store";
        response.Headers.XContentTypeOptions = "nosniff";
        if (result.IsStale)
        {
            response.Headers[HeaderNames.Warning] = ApiCatalogueContracts.StaleWarning;
        }

        await response.Body.WriteAsync(bytes, context.RequestAborted).ConfigureAwait(false);
    }

    private Task HandleScalarAsync(HttpContext context, string path, RequestDelegate next)
    {
        if (!IsGet(context.Request.Method))
        {
            return MethodNotAllowedAsync(context);
        }

        if (!_authentication.IsAuthenticated(context.Request))
        {
            return UnauthorizedAsync(context);
        }

        if (_options.Current.Documents.Count == 0)
        {
            return NotFoundAsync(context);
        }

        if (string.Equals(path, ApiCatalogueContracts.ScalarPath, StringComparison.Ordinal))
        {
            context.Request.Path = ApiCatalogueContracts.ScalarTrailingSlashPath;
        }

        context.Response.Headers[HeaderNames.CacheControl] = "no-store";
        return next(context);
    }
}
