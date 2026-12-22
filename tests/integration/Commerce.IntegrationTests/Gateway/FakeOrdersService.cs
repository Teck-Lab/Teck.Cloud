using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Teck.Cloud.Commerce.Contracts;
using LicensingV2 = Teck.Cloud.Commerce.Licensing.V2;

namespace Commerce.IntegrationTests.Gateway;

/// <summary>
/// Controllable Orders HTTP surface used behind the real customer YARP edge. It reproduces the
/// customer order projection's license resolution and calls the fake private v2 Licensing service.
/// </summary>
internal sealed class FakeOrdersService
{
    private readonly FakeCommerceScript _script;
    private readonly CommerceCallRecorder _recorder;
    private readonly LicensingV2.Licensing.LicensingClient _licensing;

    /// <summary>Initializes a new instance of the <see cref="FakeOrdersService"/> class.</summary>
    /// <param name="script">Scripted Orders and Licensing outcomes.</param>
    /// <param name="recorder">Recorder shared with the fake Licensing endpoint.</param>
    /// <param name="licensingAddress">The fake private Licensing gRPC address.</param>
    internal FakeOrdersService(FakeCommerceScript script, CommerceCallRecorder recorder, Uri licensingAddress)
    {
        _script = script;
        _recorder = recorder;
        _licensing = new LicensingV2.Licensing.LicensingClient(
            GrpcChannel.ForAddress(licensingAddress, new GrpcChannelOptions
            {
                HttpHandler = new SocketsHttpHandler { EnableMultipleHttp2Connections = true },
            }));
    }

    internal void Map(IEndpointRouteBuilder endpoints)
    {
        _ = endpoints.MapGet("/v1/commerce/orders/{orderId:guid}", GetOrderAsync);
        _ = endpoints.MapGet("/v1/commerce/orders", (Delegate)ListOrdersAsync);
        _ = endpoints.MapPost("/v1/commerce/orders", (Delegate)CreateOrderAsync);
    }

    private static IResult Problem(int status, string code) =>
        Results.Json(
            new JsonObject
            {
                ["type"] = "https://api.teck.cloud/problems/" + code,
                ["title"] = code,
                ["status"] = status,
                ["code"] = code,
            },
            contentType: "application/problem+json",
            statusCode: status);

    private static string? TenantFromAuthorization(string authorization)
    {
        const string Bearer = "Bearer ";
        var token = authorization.StartsWith(Bearer, StringComparison.OrdinalIgnoreCase)
            ? authorization[Bearer.Length..].Trim()
            : string.Empty;
        var parts = token.Split('.');
        if (parts.Length != 3)
        {
            return null;
        }

        var body = parts[1].Replace('-', '+').Replace('_', '/');
        body = body.PadRight(body.Length + ((4 - (body.Length % 4)) % 4), '=');
        try
        {
            using var payload = JsonDocument.Parse(Convert.FromBase64String(body));
            return TenantFromPayload(payload.RootElement);
        }
        catch (Exception exception) when (exception is FormatException or JsonException)
        {
            return null;
        }
    }

    private static string? TenantFromPayload(JsonElement root)
    {
        if (root.TryGetProperty("organization", out var organizations))
        {
            if (organizations.ValueKind == JsonValueKind.Object)
            {
                foreach (var organization in organizations.EnumerateObject())
                {
                    if (organization.Value.ValueKind == JsonValueKind.Object
                        && organization.Value.TryGetProperty("id", out var id)
                        && Guid.TryParseExact(id.GetString(), "D", out var parsed))
                    {
                        return parsed.ToString("D");
                    }

                    if (organization.Value.ValueKind == JsonValueKind.String
                        && Guid.TryParseExact(organization.Value.GetString(), "D", out var direct))
                    {
                        return direct.ToString("D");
                    }
                }
            }
            else if (organizations.ValueKind == JsonValueKind.Array)
            {
                foreach (var organization in organizations.EnumerateArray())
                {
                    if (organization.ValueKind == JsonValueKind.Object
                        && organization.TryGetProperty("id", out var id)
                        && Guid.TryParseExact(id.GetString(), "D", out var parsed))
                    {
                        return parsed.ToString("D");
                    }
                }
            }
        }

        return root.TryGetProperty("tenant_id", out var tenant)
            && Guid.TryParseExact(tenant.GetString(), "D", out var canonical)
            ? canonical.ToString("D")
            : null;
    }

    private static OrderResolution.Failed DependencyUnavailable() =>
        new(StatusCodes.Status503ServiceUnavailable, "dependency_unavailable");

    private static OrderResolution.Failed Forbidden() => new(StatusCodes.Status403Forbidden, "forbidden");

    private static LicenseEnvelopeFixture? ResolvedLicense(CustomerOrderFixture order) =>
        string.Equals(order.Status, CommerceFixtures.ActiveStatus, StringComparison.Ordinal)
            ? CommerceFixtures.Envelope()
            : null;

    private async Task<IResult> GetOrderAsync(Guid orderId, HttpContext http)
    {
        var orderKey = orderId.ToString("D");
        var tenant = TenantFromAuthorization(http.Request.Headers.Authorization.ToString());
        Record("GetCustomerOrder", http, orderId, tenant);

        switch (_script.NextOrder(orderKey))
        {
            case CustomerOrderReply.Failed failed:
                return Problem(failed.Status, failed.Code);
            case CustomerOrderReply.Success success:
                var resolution = await ResolveAsync(success.Order, tenant, http.RequestAborted).ConfigureAwait(false);
                return resolution switch
                {
                    OrderResolution.Ok resolved => Results.Json(resolved.Order.ToJson(resolved.License), statusCode: StatusCodes.Status200OK),
                    OrderResolution.Failed failed => Problem(failed.Status, failed.Code),
                    _ => throw new InvalidOperationException("Unknown resolution."),
                };
            default:
                throw new InvalidOperationException("Unknown order reply.");
        }
    }

    private async Task<IResult> ListOrdersAsync(HttpContext http)
    {
        var tenant = TenantFromAuthorization(http.Request.Headers.Authorization.ToString());
        var limit = http.Request.Query["limit"].ToString();
        var cursor = http.Request.Query["cursor"].ToString();
        Record("ListCustomerOrders", http, orderId: null, tenant, limit: limit, cursor: cursor);

        switch (_script.NextPage())
        {
            case ListOrdersReply.Failed failed:
                return Problem(failed.Status, failed.Code);
            case ListOrdersReply.Success page:
                var items = new List<CustomerOrderFixture>(page.Items.Count);
                foreach (var item in page.Items)
                {
                    var resolution = await ResolveAsync(item, tenant, http.RequestAborted).ConfigureAwait(false);
                    if (resolution is OrderResolution.Failed failure)
                    {
                        return Problem(failure.Status, failure.Code);
                    }

                    items.Add(((OrderResolution.Ok)resolution).Order);
                }

                items.Sort(static (left, right) =>
                {
                    var byUpdated = right.UpdatedAt.CompareTo(left.UpdatedAt);
                    return byUpdated != 0
                        ? byUpdated
                        : string.CompareOrdinal(left.OrderId.ToString("D"), right.OrderId.ToString("D"));
                });
                var orderItems = new JsonArray();
                foreach (var item in items)
                {
                    orderItems.Add(item.ToJson(ResolvedLicense(item)));
                }

                return Results.Json(
                    new JsonObject
                    {
                        ["items"] = orderItems,
                        ["nextCursor"] = page.HasNextCursor ? page.NextCursor : null,
                    },
                    statusCode: StatusCodes.Status200OK);
            default:
                throw new InvalidOperationException("Unknown page reply.");
        }
    }

    private async Task<IResult> CreateOrderAsync(HttpContext http)
    {
        var tenant = TenantFromAuthorization(http.Request.Headers.Authorization.ToString());
        var body = await JsonNode.ParseAsync(http.Request.Body, cancellationToken: http.RequestAborted).ConfigureAwait(false);
        var basketRevision = body?["basketRevision"]?.GetValue<uint>();
        var idempotencyKey = http.Request.Headers["Idempotency-Key"].ToString();
        Record("CreateOrder", http, orderId: null, tenant, basketRevision: basketRevision, idempotencyKey: idempotencyKey);

        switch (_script.NextCreate())
        {
            case CreateOrderReply.Failed failed:
                return Problem(failed.Status, failed.Code);
            case CreateOrderReply.Success created:
                var resolution = await ResolveAsync(created.Order, tenant, http.RequestAborted).ConfigureAwait(false);
                return resolution switch
                {
                    OrderResolution.Ok resolved => Results.Json(
                        new JsonObject
                        {
                            ["order"] = resolved.Order.ToJson(resolved.License),
                            ["checkoutUrl"] = created.HasCheckoutUrl ? created.CheckoutUrl : null,
                        },
                        statusCode: StatusCodes.Status201Created),
                    OrderResolution.Failed failed => Problem(failed.Status, failed.Code),
                    _ => throw new InvalidOperationException("Unknown resolution."),
                };
            default:
                throw new InvalidOperationException("Unknown create reply.");
        }
    }

    private async Task<OrderResolution> ResolveAsync(CustomerOrderFixture order, string? tenant, CancellationToken cancellationToken)
    {
        if (!string.Equals(order.Status, CommerceFixtures.ActiveStatus, StringComparison.Ordinal))
        {
            return new OrderResolution.Ok(order, License: null);
        }

        if (order.DesiredRevision is not > 0 || tenant is null)
        {
            return DependencyUnavailable();
        }

        var initial = await LookupAsync(tenant, order, order.DesiredRevision.Value, cancellationToken).ConfigureAwait(false);
        if (initial.Envelope is not null)
        {
            return new OrderResolution.Ok(order, initial.Envelope);
        }

        if (initial.Status != OrderLookupStatus.Missing)
        {
            return initial.Status == OrderLookupStatus.Forbidden ? Forbidden() : DependencyUnavailable();
        }

        _recorder.Record(new RecordedCommerceCall
        {
            Method = "GetCustomerOrder",
            OrderId = order.OrderId.ToString("D"),
            TenantId = tenant,
            Path = "/v1/commerce/orders/" + order.OrderId.ToString("D"),
        });
        var reread = _script.NextOrder(order.OrderId.ToString("D"));
        if (reread is CustomerOrderReply.Failed failed)
        {
            return new OrderResolution.Failed(failed.Status, failed.Code);
        }

        var fresh = ((CustomerOrderReply.Success)reread).Order;
        if (!string.Equals(fresh.Status, CommerceFixtures.ActiveStatus, StringComparison.Ordinal))
        {
            return new OrderResolution.Ok(fresh, License: null);
        }

        if (fresh.DesiredRevision is not > 0)
        {
            return DependencyUnavailable();
        }

        var confirm = await LookupAsync(tenant, fresh, fresh.DesiredRevision.Value, cancellationToken).ConfigureAwait(false);
        return confirm.Envelope is not null
            ? new OrderResolution.Ok(fresh, confirm.Envelope)
            : DependencyUnavailable();
    }

    private async Task<OrderLookup> LookupAsync(string tenant, CustomerOrderFixture order, uint generation, CancellationToken cancellationToken)
    {
        var request = new LicensingV2.GetCurrentLicenseRequest
        {
            TenantId = tenant,
            OrderId = order.OrderId.ToString("D"),
            SubscriptionId = order.SubscriptionId.ToString("D"),
            DesiredRevision = generation,
        };
        var headers = new Metadata
        {
            { "authorization", "Bearer fixture-orders-workload" },
            { CommerceAuth.TenantBindingMetadataKey, tenant },
            { CommerceAuth.OrderBindingMetadataKey, order.OrderId.ToString("D") },
            { CommerceAuth.SubscriptionBindingMetadataKey, order.SubscriptionId.ToString("D") },
            { CommerceAuth.DesiredRevisionBindingMetadataKey, generation.ToString(CultureInfo.InvariantCulture) },
        };
        try
        {
            var call = _licensing.GetCurrentLicenseAsync(request, new CallOptions(headers, cancellationToken: cancellationToken));
            var response = await call.ResponseAsync.ConfigureAwait(false);
            if (call.GetTrailers().Any(entry => string.Equals(entry.Key, CommerceRpc.ErrorTrailer, StringComparison.Ordinal)))
            {
                return new OrderLookup(OrderLookupStatus.Failure, Envelope: null);
            }

            var envelope = response.License;
            return envelope is null
                || string.IsNullOrWhiteSpace(envelope.Document)
                || string.IsNullOrWhiteSpace(envelope.KeyId)
                || envelope.Revision == 0
                || envelope.ExpiresAt is null
                ? new OrderLookup(OrderLookupStatus.Failure, Envelope: null)
                : new OrderLookup(
                    OrderLookupStatus.Success,
                    new LicenseEnvelopeFixture(
                        envelope.Document,
                        envelope.KeyId,
                        envelope.Revision,
                        envelope.ExpiresAt.ToDateTimeOffset()));
        }
        catch (RpcException error)
        {
            var code = CommerceRpc.ReadErrorCode(error.StatusCode, error.Trailers);
            return code switch
            {
                CommerceErrorCodes.NotFound => new OrderLookup(OrderLookupStatus.Missing, Envelope: null),
                CommerceErrorCodes.Forbidden => new OrderLookup(OrderLookupStatus.Forbidden, Envelope: null),
                _ => new OrderLookup(OrderLookupStatus.Failure, Envelope: null),
            };
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or OperationCanceledException)
        {
            return new OrderLookup(OrderLookupStatus.Failure, Envelope: null);
        }
    }

    private void Record(
        string method,
        HttpContext http,
        Guid? orderId,
        string? tenant,
        string? limit = null,
        string? cursor = null,
        uint? basketRevision = null,
        string? idempotencyKey = null)
    {
        _recorder.Record(new RecordedCommerceCall
        {
            Method = method,
            Path = http.Request.Path.Value,
            HttpMethod = http.Request.Method,
            TenantId = tenant,
            OrderId = orderId?.ToString("D"),
            Limit = uint.TryParse(limit, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedLimit) ? parsedLimit : null,
            Cursor = string.IsNullOrEmpty(cursor) ? null : cursor,
            BasketRevision = basketRevision,
            IdempotencyKey = idempotencyKey,
            Metadata = [.. http.Request.Headers.Select(entry => new KeyValuePair<string, string>(entry.Key, entry.Value.ToString()))],
        });
    }
}
