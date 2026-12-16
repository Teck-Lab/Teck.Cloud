using System.Collections.Frozen;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;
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
    private const string JsonMediaType = "application/json";
    private const string ProblemMediaType = "application/problem+json";
    private const int MaximumProblemBytes = 64 * 1024;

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
            await CommerceEdgeProblems.WriteAsync(http, CommerceProblemFactory.FromCode(CommerceErrorCodes.NotFound)).ConfigureAwait(false);
            return;
        }

        var proxyRequest = context.ProxyRequest;
        proxyRequest.Headers.Clear();
        proxyRequest.Content?.Headers.Clear();

        if (route.RequiresIdempotencyKey)
        {
            if (!TryIdempotencyKey(http.Request, out var idempotencyKey))
            {
                await CommerceEdgeProblems.WriteAsync(http, CommerceProblemFactory.FromCode(CommerceErrorCodes.InvalidRequest)).ConfigureAwait(false);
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

        await CommerceEdgeProblems.WriteAsync(http, result.Problem).ConfigureAwait(false);
    }

    /// <summary>Rejects undeclared successes and redirects and projects only allowlisted Problem fields.</summary>
    /// <param name="context">The YARP response transform context.</param>
    /// <returns>The transform task.</returns>
    internal static async ValueTask ApplyResponseAsync(ResponseTransformContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var http = context.HttpContext;
        var response = http.Response;
        _ = response.Headers.Remove(HeaderNames.SetCookie);
        response.Headers.CacheControl = "no-store";

        var proxyResponse = context.ProxyResponse;
        if (proxyResponse is null)
        {
            // The edge middleware maps the YARP forwarder failure status to the frozen Problem.
            return;
        }

        var route = CurrentRoute(http);
        if (route is null)
        {
            await FailClosedAsync(http, context).ConfigureAwait(false);
            return;
        }

        var status = (int)proxyResponse.StatusCode;
        var mediaType = proxyResponse.Content.Headers.ContentType?.MediaType;
        if (status is >= 200 and < 300)
        {
            if (status == route.SuccessStatus && string.Equals(mediaType, JsonMediaType, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            await FailClosedAsync(http, context).ConfigureAwait(false);
            return;
        }

        if (status is (< 200) or (>= 300 and < 400)
            || !string.Equals(mediaType, ProblemMediaType, StringComparison.OrdinalIgnoreCase)
            || proxyResponse.Content.Headers.ContentEncoding.Count != 0)
        {
            await FailClosedAsync(http, context).ConfigureAwait(false);
            return;
        }

        var body = await ReadBoundedAsync(proxyResponse.Content, context.CancellationToken).ConfigureAwait(false);
        if (body is null || !CommerceProblemProjection.TryProject(body, status, route, out var problem) || problem is null)
        {
            await FailClosedAsync(http, context).ConfigureAwait(false);
            return;
        }

        context.SuppressResponseBody = true;
        await CommerceEdgeProblems.WriteAsync(http, problem).ConfigureAwait(false);
    }

    private static Task FailClosedAsync(HttpContext http, ResponseTransformContext context)
    {
        context.SuppressResponseBody = true;
        return CommerceEdgeProblems.WriteAsync(http, CommerceProblemFactory.DependencyUnavailable());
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

    private static async Task<byte[]?> ReadBoundedAsync(HttpContent content, CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength is > MaximumProblemBytes)
        {
            return null;
        }

        var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var buffer = new byte[MaximumProblemBytes + 1];
            var total = 0;
            while (total < buffer.Length)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(total), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                total += read;
            }

            return total <= MaximumProblemBytes ? buffer[..total] : null;
        }
        finally
        {
            await stream.DisposeAsync().ConfigureAwait(false);
        }
    }
}
