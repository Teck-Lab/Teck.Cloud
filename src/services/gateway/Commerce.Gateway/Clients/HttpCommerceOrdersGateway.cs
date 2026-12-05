using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Grpc.Core;
using SharedKernel.Infrastructure.Auth;
using Teck.Cloud.Commerce.Contracts;
using Teck.Cloud.Commerce.Gateway.Errors;
using Teck.Cloud.Commerce.Gateway.Models;

#pragma warning disable IDE0305, SA1204

namespace Teck.Cloud.Commerce.Gateway.Clients;

/// <summary>Maps the edge port onto the Orders-owned internal HTTP endpoints.</summary>
public sealed class HttpCommerceOrdersGateway : ICommerceOrdersGateway
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    private readonly HttpClient _client;
    private readonly IAccessTokenProvider _tokens;

    /// <summary>Initializes a new instance of the <see cref="HttpCommerceOrdersGateway"/> class.</summary>
    /// <param name="client">The Orders HTTP client.</param>
    /// <param name="tokens">The audience-scoped credential source.</param>
    public HttpCommerceOrdersGateway(HttpClient client, IAccessTokenProvider tokens)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(tokens);
        _client = client;
        _tokens = tokens;
    }

    /// <inheritdoc/>
    public async Task<CatalogView> GetCatalogAsync(CancellationToken cancellationToken)
    {
        var json = await SendAsync(HttpMethod.Get, "/v1/commerce/catalog", content: null, cancellationToken).ConfigureAwait(false);
        return new CatalogView(
            json["offers"]!.AsArray().Select(offer => new OfferView(
                offer!["offerId"]!.GetValue<string>(),
                offer["tier"]!.GetValue<string>(),
                offer["displayName"]!.GetValue<string>(),
                Money(offer["basePrice"]!),
                offer["addOns"]!.AsArray().Select(addOn => new AddOnView(
                    addOn!["code"]!.GetValue<string>(),
                    addOn["displayName"]!.GetValue<string>(),
                    Money(addOn["price"]!))).ToArray())).ToArray());
    }

    /// <inheritdoc/>
    public async Task<BasketView> GetBasketAsync(CancellationToken cancellationToken) =>
        ToBasket(await SendAsync(HttpMethod.Get, "/v1/commerce/basket", content: null, cancellationToken).ConfigureAwait(false));

    /// <inheritdoc/>
    public async Task<BasketView> PutBasketAsync(BasketSelectionView? selection, uint expectedRevision, CancellationToken cancellationToken)
    {
        var body = new JsonObject { ["expectedRevision"] = expectedRevision };
        if (selection is not null)
        {
            body["selection"] = new JsonObject
            {
                ["offerId"] = selection.OfferId,
                ["addOnCodes"] = new JsonArray(selection.AddOnCodes.Select(code => (JsonNode)JsonValue.Create(code)).ToArray()),
            };
        }

        return ToBasket(await SendAsync(HttpMethod.Put, "/v1/commerce/basket", body, cancellationToken).ConfigureAwait(false));
    }

    /// <inheritdoc/>
    public async Task<CreateOrderSnapshot> CreateOrderAsync(uint basketRevision, string idempotencyKey, CancellationToken cancellationToken)
    {
        var json = await SendAsync(
            HttpMethod.Post,
            "/v1/commerce/orders",
            new JsonObject { ["basketRevision"] = basketRevision },
            cancellationToken,
            idempotencyKey).ConfigureAwait(false);
        return new CreateOrderSnapshot(ToCustomerOrder(json["order"]!), json["checkoutUrl"]?.GetValue<string>());
    }

    /// <inheritdoc/>
    public async Task<CustomerOrderPageSnapshot> ListCustomerOrdersAsync(uint limit, string? cursor, CancellationToken cancellationToken)
    {
        var path = "/v1/commerce/orders?limit=" + limit.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (!string.IsNullOrEmpty(cursor))
        {
            path += "&cursor=" + Uri.EscapeDataString(cursor);
        }

        var json = await SendAsync(HttpMethod.Get, path, content: null, cancellationToken).ConfigureAwait(false);
        return new CustomerOrderPageSnapshot(
            json["items"]!.AsArray().Select(item => ToCustomerOrder(item!)).ToArray(),
            json["nextCursor"]?.GetValue<string>());
    }

    /// <inheritdoc/>
    public async Task<CustomerOrderSnapshot> GetCustomerOrderAsync(Guid orderId, CancellationToken cancellationToken) =>
        ToCustomerOrder(await SendAsync(
            HttpMethod.Get,
            "/v1/commerce/orders/" + orderId.ToString("D"),
            content: null,
            cancellationToken).ConfigureAwait(false));

    /// <inheritdoc/>
    public async Task<AdminOrderPageSnapshot> ListAdminOrdersAsync(string tenantId, uint limit, string? cursor, CancellationToken cancellationToken)
    {
        var path = "/v1/admin/commerce/tenants/" + Uri.EscapeDataString(tenantId) + "/orders?limit=" + limit.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (!string.IsNullOrEmpty(cursor))
        {
            path += "&cursor=" + Uri.EscapeDataString(cursor);
        }

        var json = await SendAsync(HttpMethod.Get, path, content: null, cancellationToken).ConfigureAwait(false);
        return new AdminOrderPageSnapshot(
            json["items"]!.AsArray().Select(item => ToAdminOrder(item!)).ToArray(),
            json["nextCursor"]?.GetValue<string>());
    }

    /// <inheritdoc/>
    public async Task<AdminOrderSnapshot> GetAdminOrderAsync(string tenantId, Guid orderId, CancellationToken cancellationToken) =>
        ToAdminOrder(await SendAsync(
            HttpMethod.Get,
            "/v1/admin/commerce/tenants/" + Uri.EscapeDataString(tenantId) + "/orders/" + orderId.ToString("D"),
            content: null,
            cancellationToken).ConfigureAwait(false));

    /// <inheritdoc/>
    public async Task<AdminOrderSnapshot> DecideOrderAsync(string tenantId, Guid orderId, AdminDecision decision, string reason, uint expectedRevision, CancellationToken cancellationToken) =>
        ToAdminOrder(await SendAsync(
            HttpMethod.Post,
            "/v1/admin/commerce/tenants/" + Uri.EscapeDataString(tenantId) + "/orders/" + orderId.ToString("D") + "/decision",
            new JsonObject
            {
                ["decision"] = decision == AdminDecision.Approve ? "approve" : "reject",
                ["reason"] = reason,
                ["expectedRevision"] = expectedRevision,
            },
            cancellationToken).ConfigureAwait(false));

    /// <inheritdoc/>
    public async Task<AdminOrderSnapshot> RecordPlacementEvidenceAsync(string tenantId, Guid orderId, Guid placementId, string evidenceReference, uint expectedRevision, CancellationToken cancellationToken) =>
        ToAdminOrder(await SendAsync(
            HttpMethod.Post,
            "/v1/admin/commerce/tenants/" + Uri.EscapeDataString(tenantId) + "/orders/" + orderId.ToString("D") + "/placement-evidence",
            new JsonObject
            {
                ["placementId"] = placementId.ToString("D"),
                ["evidenceReference"] = evidenceReference,
                ["expectedRevision"] = expectedRevision,
            },
            cancellationToken).ConfigureAwait(false));

    private async Task<JsonNode> SendAsync(
        HttpMethod method,
        string path,
        JsonNode? content,
        CancellationToken cancellationToken,
        string? idempotencyKey = null)
    {
        using var request = new HttpRequestMessage(method, path);
        var token = await _tokens.GetTokenAsync(CommerceAuth.OrdersAudience, cancellationToken).ConfigureAwait(false);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (idempotencyKey is not null)
        {
            _ = request.Headers.TryAddWithoutValidation("Idempotency-Key", idempotencyKey);
        }

        if (content is not null)
        {
            request.Content = JsonContent.Create(content, options: WebJson);
        }

        using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.Created or HttpStatusCode.NoContent))
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var code = string.IsNullOrWhiteSpace(body)
                ? null
                : JsonNode.Parse(body)?["title"]?.GetValue<string>();
            throw Failure(response.StatusCode, code);
        }

        if (response.StatusCode == HttpStatusCode.NoContent)
        {
            return new JsonObject();
        }

        var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        return await JsonNode.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false)
            ?? throw new CommerceDependencyException("Orders returned an empty body.");
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Style", "IDE0072:Populate switch", Justification = "The default maps unknown statuses to dependency-unavailable.")]
    private static RpcException Failure(HttpStatusCode status, string? code) =>
        code is not null && IsKnown(code)
            ? CommerceRpc.Error(code)
            : CommerceRpc.Error(status switch
            {
                HttpStatusCode.BadRequest => CommerceErrorCodes.InvalidRequest,
                HttpStatusCode.Unauthorized => CommerceErrorCodes.Unauthenticated,
                HttpStatusCode.Forbidden => CommerceErrorCodes.Forbidden,
                HttpStatusCode.NotFound => CommerceErrorCodes.NotFound,
                HttpStatusCode.Conflict => CommerceErrorCodes.StaleRevision,
                HttpStatusCode.UnprocessableEntity => CommerceErrorCodes.UnsupportedOption,
                _ => CommerceErrorCodes.DependencyUnavailable,
            });

    private static bool IsKnown(string code) =>
        string.Equals(code, CommerceErrorCodes.InvalidRequest, StringComparison.Ordinal)
        || string.Equals(code, CommerceErrorCodes.Unauthenticated, StringComparison.Ordinal)
        || string.Equals(code, CommerceErrorCodes.Forbidden, StringComparison.Ordinal)
        || string.Equals(code, CommerceErrorCodes.NotFound, StringComparison.Ordinal)
        || string.Equals(code, CommerceErrorCodes.IdempotencyConflict, StringComparison.Ordinal)
        || string.Equals(code, CommerceErrorCodes.StaleRevision, StringComparison.Ordinal)
        || string.Equals(code, CommerceErrorCodes.InvalidTransition, StringComparison.Ordinal)
        || string.Equals(code, CommerceErrorCodes.UnsupportedOption, StringComparison.Ordinal)
        || string.Equals(code, CommerceErrorCodes.DependencyUnavailable, StringComparison.Ordinal);

    private static CustomerOrderSnapshot ToCustomerOrder(JsonNode order) => new(
        Guid.Parse(order["orderId"]!.GetValue<string>()),
        Guid.Parse(order["subscriptionId"]!.GetValue<string>()),
        order["tier"]!.GetValue<string>(),
        order["addOnCodes"]!.AsArray().Select(code => code!.GetValue<string>()).ToArray(),
        Money(order["total"]!),
        order["status"]!.GetValue<string>(),
        order["revision"]!.GetValue<uint>(),
        Instant(order["createdAt"]!.GetValue<string>()),
        Instant(order["updatedAt"]!.GetValue<string>()),
        order["desiredRevision"] is { } revision ? revision.GetValue<uint>() : null,
        License: null);

    private static AdminOrderSnapshot ToAdminOrder(JsonNode order) => new(
        Guid.Parse(order["orderId"]!.GetValue<string>()),
        Guid.Parse(order["subscriptionId"]!.GetValue<string>()),
        order["tier"]!.GetValue<string>(),
        order["addOnCodes"]!.AsArray().Select(code => code!.GetValue<string>()).ToArray(),
        Money(order["total"]!),
        order["status"]!.GetValue<string>(),
        order["revision"]!.GetValue<uint>(),
        Instant(order["createdAt"]!.GetValue<string>()),
        Instant(order["updatedAt"]!.GetValue<string>()),
        new PaymentView(order["payment"]!["status"]!.GetValue<string>(), order["payment"]!["paidThrough"]?.GetValue<string>()),
        new ApprovalView(
            order["approval"]!["status"]!.GetValue<string>(),
            order["approval"]!["actorId"]?.GetValue<string>(),
            order["approval"]!["reason"]?.GetValue<string>(),
            order["approval"]!["occurredAt"]?.GetValue<string>()),
        new FulfillmentView(
            order["fulfillment"]!["status"]!.GetValue<string>(),
            order["fulfillment"]!["placementId"] is { } placement ? Guid.Parse(placement.GetValue<string>()) : null,
            order["fulfillment"]!["evidenceReference"]?.GetValue<string>(),
            order["fulfillment"]!["observedAt"]?.GetValue<string>(),
            order["fulfillment"]!["failureCode"]?.GetValue<string>()),
        order["audit"]!.AsArray().Select(entry => new AuditEntryView(
            Guid.Parse(entry!["orderId"]!.GetValue<string>()),
            entry["actorId"]!.GetValue<string>(),
            entry["action"]!.GetValue<string>(),
            entry["reason"]?.GetValue<string>(),
            entry["occurredAt"]!.GetValue<string>())).ToArray());

    private static BasketView ToBasket(JsonNode basket) => new(
        basket["selection"] is null
            ? null
            : new BasketSelectionView(
                basket["selection"]!["offerId"]!.GetValue<string>(),
                basket["selection"]!["addOnCodes"]!.AsArray().Select(code => code!.GetValue<string>()).ToArray()),
        basket["revision"]!.GetValue<uint>(),
        basket["total"] is null ? null : Money(basket["total"]!));

    private static MoneyView Money(JsonNode money) =>
        new(money["amountMinor"]!.GetValue<long>(), money["currency"]!.GetValue<string>());

    private static DateTimeOffset Instant(string value) => DateTimeOffset.Parse(value, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal);
}

#pragma warning restore IDE0305, SA1204
