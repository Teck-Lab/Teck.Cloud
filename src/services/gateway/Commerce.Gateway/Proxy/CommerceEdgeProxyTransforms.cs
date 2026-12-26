using System.Collections.Frozen;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Net.Http.Headers;
using Teck.Cloud.Commerce.Contracts;
using Teck.Cloud.Commerce.Gateway.Errors;
using Teck.Cloud.Commerce.Gateway.Http;
using Yarp.ReverseProxy.Model;
using Yarp.ReverseProxy.Transforms;

namespace Teck.Cloud.Commerce.Gateway.Proxy;

/// <summary>Applies the frozen edge request and response hygiene to every admitted operation.</summary>
internal static partial class CommerceEdgeProxyTransforms
{
    /// <summary>The single telemetry correlation header forwarded to Orders.</summary>
    internal const string CorrelationHeader = "X-Correlation-ID";

    private const string IdempotencyHeader = "Idempotency-Key";

    private static readonly FrozenSet<string> BodyOperations = new HashSet<string>(StringComparer.Ordinal)
    {
        "putCommerceBasket",
        "createCommerceOrder",
        "decideAdminCommerceOrder",
        "recordAdminPlacementEvidence",
    }.ToFrozenSet(StringComparer.Ordinal);

    private static readonly string[] TraceHeaders = ["traceparent", "tracestate"];

    [GeneratedRegex("^[A-Za-z0-9._-]{1,64}$", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex CorrelationPattern { get; }

    /// <summary>Sets the delegated bearer, correlation identifier and exact inbound headers.</summary>
    /// <param name="context">The YARP request transform context.</param>
    /// <returns>The transform task.</returns>
    internal static async ValueTask ApplyRequestAsync(RequestTransformContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var http = context.HttpContext;
        var route = CurrentRoute(http);
        if (route is null)
        {
            await CommerceHttpResults.WriteProblemAsync(http, CommerceProblemFactory.FromCode(CommerceErrorCodes.NotFound)).ConfigureAwait(false);
            return;
        }

        var proxyRequest = context.ProxyRequest;
        proxyRequest.Headers.Clear();
        proxyRequest.Content?.Headers.Clear();

        if (route.RequiresIdempotencyKey)
        {
            if (!TryIdempotencyKey(http.Request, out var idempotencyKey))
            {
                await CommerceHttpResults.WriteProblemAsync(http, CommerceProblemFactory.FromCode(CommerceErrorCodes.InvalidRequest)).ConfigureAwait(false);
                return;
            }

            _ = proxyRequest.Headers.TryAddWithoutValidation(IdempotencyHeader, idempotencyKey);
        }

        _ = proxyRequest.Headers.TryAddWithoutValidation(CorrelationHeader, CorrelationId(http.Request));
        CopyAllowedRequestHeaders(http.Request, proxyRequest, route);

        var exchange = http.RequestServices.GetRequiredService<IOrdersHttpTokenExchange>();
        var result = await exchange.ExchangeAsync(http, context.CancellationToken).ConfigureAwait(false);
        if (result.Problem is null)
        {
            proxyRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", result.AccessToken);
            return;
        }

        await CommerceHttpResults.WriteProblemAsync(http, result.Problem).ConfigureAwait(false);
    }

    /// <summary>Leaves downstream bodies to YARP and applies only edge response policy.</summary>
    /// <param name="context">The YARP response transform context.</param>
    /// <returns>The transform task.</returns>
    internal static async ValueTask ApplyResponseAsync(ResponseTransformContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.ProxyResponse is not { } upstream)
        {
            return;
        }

        var http = context.HttpContext;
        if ((int)upstream.StatusCode is StatusCodes.Status301MovedPermanently or StatusCodes.Status302Found
            or StatusCodes.Status303SeeOther or StatusCodes.Status307TemporaryRedirect or StatusCodes.Status308PermanentRedirect)
        {
            context.SuppressResponseBody = true;
            http.Response.Clear();
            await CommerceHttpResults.WriteProblemAsync(http, CommerceProblemFactory.DependencyUnavailable()).ConfigureAwait(false);
            return;
        }

        // Even an empty error response belongs to the service.
        if (http.Features.Get<IStatusCodePagesFeature>() is { } pages)
        {
            pages.Enabled = false;
        }

        _ = http.Response.Headers.Remove(HeaderNames.SetCookie);
        _ = http.Response.Headers.Remove(HeaderNames.Authorization);
        _ = http.Response.Headers.Remove(HeaderNames.ProxyAuthorization);
        http.Response.Headers.CacheControl = "no-store";
    }

    private static CommerceEdgeRoute? CurrentRoute(HttpContext context) =>
        CommerceEdgeRouteTable.Find(context.GetEndpoint()?.Metadata.GetMetadata<RouteModel>()?.Config.RouteId);

    private static void CopyAllowedRequestHeaders(
        HttpRequest request,
        HttpRequestMessage proxyRequest,
        CommerceEdgeRoute route)
    {
        CopyRequestHeader(request, proxyRequest, HeaderNames.Accept);
        if (BodyOperations.Contains(route.RouteId)
            && proxyRequest.Content is not null
            && !string.IsNullOrWhiteSpace(request.ContentType))
        {
            _ = proxyRequest.Content.Headers.TryAddWithoutValidation(HeaderNames.ContentType, request.ContentType);
        }

        foreach (var header in TraceHeaders)
        {
            CopyRequestHeader(request, proxyRequest, header);
        }
    }

    private static void CopyRequestHeader(HttpRequest request, HttpRequestMessage proxyRequest, string header)
    {
        foreach (var value in request.Headers[header].Where(static value => !string.IsNullOrEmpty(value)))
        {
            _ = proxyRequest.Headers.TryAddWithoutValidation(header, value);
        }
    }

    private static bool TryIdempotencyKey(HttpRequest request, out string idempotencyKey)
    {
        idempotencyKey = string.Empty;
        var values = request.Headers[IdempotencyHeader];
        if (values.Count != 1 || values[0] is not { } candidate || !CommerceRequestValidation.TryUuid(candidate, out _))
        {
            return false;
        }

        idempotencyKey = candidate;
        return true;
    }

    private static string CorrelationId(HttpRequest request)
    {
        var values = request.Headers[CorrelationHeader];
        return values.Count == 1 && values[0] is { } candidate && CorrelationPattern.IsMatch(candidate)
            ? candidate
            : Guid.NewGuid().ToString("D");
    }
}
