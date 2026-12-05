using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using ErrorOr;
using SharedKernel.Core.MultiTenancy;
using SharedKernel.Infrastructure.MultiTenancy;
using Teck.Cloud.Commerce.Contracts;
using Teck.Cloud.Commerce.Orders.Application.Baskets.Features.GetBasket.V1;
using Teck.Cloud.Commerce.Orders.Application.Baskets.Features.PutBasket.V1;
using Teck.Cloud.Commerce.Orders.Application.Catalog.Features.GetCatalog.V1;
using Teck.Cloud.Commerce.Orders.Application.Orders.Features.CreateOrder.V1;
using Teck.Cloud.Commerce.Orders.Application.Orders.Features.GetCustomerOrder.V1;
using Teck.Cloud.Commerce.Orders.Application.Orders.Features.ListCustomerOrders.V1;
using Teck.Cloud.Commerce.Orders.Application.Orders.Responses;
using Teck.Cloud.Commerce.Orders.Domain.Common;
using Wolverine;
using LicensingV2 = Teck.Cloud.Commerce.Licensing.V2;

namespace Teck.Cloud.Commerce.Orders.Host.Http;

/// <summary>Orders-owned customer HTTP endpoints.</summary>
public static class CommerceHttpEndpoints
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    /// <summary>Maps the Orders-owned customer HTTP endpoints.</summary>
    /// <param name="app">The Orders host.</param>
    public static void MapCommerceHttpEndpoints(this WebApplication app)
    {
        MapCatalog(app);
        MapBasket(app);
        MapOrders(app);
    }

    private static void MapCatalog(WebApplication app)
    {
        _ = app.MapGet(
                "/v1/commerce/catalog",
                async (IMessageBus bus, OperationContext operation, CancellationToken cancellationToken) =>
                {
                    var tenant = operation.Scope.TenantId!;
                    var result = await bus.InvokeForTenantAsync<ErrorOr<IReadOnlyList<OfferDto>>>(
                        tenant,
                        new GetCatalogQuery(tenant),
                        cancellationToken).ConfigureAwait(false);
                    return result.IsError
                        ? Failure(result.FirstError.Code)
                        : Results.Json(new { offers = result.Value.Select(ToOfferView) }, WebJson);
                })
            .RequireAuthorization(CommerceAuth.CustomerPolicy)
            .WithMetadata(OperationScope.Tenant)
            .WithName("getCommerceCatalog");
    }

    private static void MapBasket(WebApplication app)
    {
        _ = app.MapGet(
                "/v1/commerce/basket",
                async (IMessageBus bus, OperationContext operation, CancellationToken cancellationToken) =>
                {
                    var tenant = operation.Scope.TenantId!;
                    var result = await bus.InvokeForTenantAsync<ErrorOr<BasketDto>>(
                        tenant,
                        new GetBasketQuery(tenant, operation.ActorId!),
                        cancellationToken).ConfigureAwait(false);
                    return result.IsError
                        ? Failure(result.FirstError.Code)
                        : Results.Json(ToBasketView(result.Value), WebJson);
                })
            .RequireAuthorization(CommerceAuth.CustomerPolicy)
            .WithMetadata(OperationScope.Tenant)
            .WithName("getCommerceBasket");

        _ = app.MapPut(
                "/v1/commerce/basket",
                async (HttpRequest request, IMessageBus bus, OperationContext operation, CancellationToken cancellationToken) =>
                {
                    var body = await JsonNode.ParseAsync(request.Body, cancellationToken: cancellationToken).ConfigureAwait(false);
                    var expectedRevision = body?["expectedRevision"]?.GetValue<uint>();
                    var selection = body?["selection"];
                    var offerId = selection?["offerId"]?.GetValue<string>();
                    var addOnCodes = selection?["addOnCodes"]?.AsArray()
                        .Select(static code => code!.GetValue<string>())
                        .ToArray();
                    if (expectedRevision is null ||
                        (selection is not null && string.IsNullOrWhiteSpace(offerId)))
                    {
                        return Failure("invalid_request");
                    }

                    var tenant = operation.Scope.TenantId!;
                    var result = await bus.InvokeForTenantAsync<ErrorOr<BasketDto>>(
                        tenant,
                        new PutBasketCommand(
                            tenant,
                            operation.ActorId!,
                            offerId,
                            addOnCodes ?? [],
                            expectedRevision.Value),
                        cancellationToken).ConfigureAwait(false);
                    return result.IsError
                        ? Failure(result.FirstError.Code)
                        : Results.Json(ToBasketView(result.Value), WebJson);
                })
            .RequireAuthorization(CommerceAuth.CustomerPolicy)
            .WithMetadata(OperationScope.Tenant)
            .WithName("putCommerceBasket");
    }

    private static void MapOrders(WebApplication app)
    {
        MapCreateOrder(app);
        MapListOrders(app);
        MapGetOrder(app);
    }

    private static void MapCreateOrder(WebApplication app)
    {
        _ = app.MapPost(
                "/v1/commerce/orders",
                async (HttpRequest request, IMessageBus bus, OperationContext operation, CommerceLicenseResolver licenses, CancellationToken cancellationToken) =>
                {
                    var body = await JsonNode.ParseAsync(request.Body, cancellationToken: cancellationToken).ConfigureAwait(false);
                    var basketRevision = body?["basketRevision"]?.GetValue<uint>();
                    var key = request.Headers["Idempotency-Key"].ToString();
                    if (basketRevision is null || !Guid.TryParseExact(key, "D", out _))
                    {
                        return Failure("invalid_request");
                    }

                    var tenant = operation.Scope.TenantId!;
                    var result = await bus.InvokeForTenantAsync<ErrorOr<CheckoutResultDto>>(
                        tenant,
                        new CreateOrderCommand(tenant, operation.ActorId!, basketRevision.Value, key),
                        cancellationToken).ConfigureAwait(false);
                    if (result.IsError)
                    {
                        return Failure(result.FirstError.Code);
                    }

                    var resolved = await licenses.ResolveAsync(result.Value.Order, cancellationToken).ConfigureAwait(false);
                    return resolved.IsError
                        ? Failure(resolved.FirstError.Code)
                        : Results.Json(
                            new
                            {
                                order = ToCustomerOrderView(resolved.Value.Order, resolved.Value.License),
                                checkoutUrl = result.Value.CheckoutUrl,
                            },
                            WebJson,
                            statusCode: StatusCodes.Status201Created);
                })
            .RequireAuthorization(CommerceAuth.CustomerPolicy)
            .WithMetadata(OperationScope.Tenant)
            .WithName("createCommerceOrder");
    }

    private static void MapListOrders(WebApplication app)
    {
        _ = app.MapGet(
                "/v1/commerce/orders",
                async (HttpRequest request, IMessageBus bus, OperationContext operation, CommerceLicenseResolver licenses, CancellationToken cancellationToken) =>
                {
                    var limit = uint.TryParse(request.Query["limit"], out var parsed) ? parsed : 0;
                    var tenant = operation.Scope.TenantId!;
                    var result = await bus.InvokeForTenantAsync<ErrorOr<PagedResultDto<CustomerOrderDto>>>(
                        tenant,
                        new ListCustomerOrdersQuery(tenant, operation.ActorId!, limit, request.Query["cursor"]),
                        cancellationToken).ConfigureAwait(false);
                    if (result.IsError)
                    {
                        return Failure(result.FirstError.Code);
                    }

                    var resolved = new List<CommerceLicenseResolver.ResolvedOrder>(result.Value.Items.Count);
                    foreach (var order in result.Value.Items)
                    {
                        var item = await licenses.ResolveAsync(order, cancellationToken).ConfigureAwait(false);
                        if (item.IsError)
                        {
                            return Failure(item.FirstError.Code);
                        }

                        resolved.Add(item.Value);
                    }

                    resolved.Sort(static (left, right) => CompareCustomerOrders(left.Order, right.Order));
                    return Results.Json(
                        new
                        {
                            items = resolved.Select(static item => ToCustomerOrderView(item.Order, item.License)),
                            nextCursor = result.Value.NextCursor,
                        },
                        WebJson);
                })
            .RequireAuthorization(CommerceAuth.CustomerPolicy)
            .WithMetadata(OperationScope.Tenant)
            .WithName("listCommerceOrders");
    }

    private static void MapGetOrder(WebApplication app)
    {
        _ = app.MapGet(
                "/v1/commerce/orders/{orderId:guid}",
                async (Guid orderId, IMessageBus bus, OperationContext operation, CommerceLicenseResolver licenses, CancellationToken cancellationToken) =>
                {
                    var tenant = operation.Scope.TenantId!;
                    var result = await bus.InvokeForTenantAsync<ErrorOr<CustomerOrderDto>>(
                        tenant,
                        new GetCustomerOrderQuery(tenant, operation.ActorId!, orderId),
                        cancellationToken).ConfigureAwait(false);
                    if (result.IsError)
                    {
                        return Failure(result.FirstError.Code);
                    }

                    var resolved = await licenses.ResolveAsync(result.Value, cancellationToken).ConfigureAwait(false);
                    return resolved.IsError
                        ? Failure(resolved.FirstError.Code)
                        : Results.Json(ToCustomerOrderView(resolved.Value.Order, resolved.Value.License), WebJson);
                })
            .RequireAuthorization(CommerceAuth.CustomerPolicy)
            .WithMetadata(OperationScope.Tenant)
            .WithName("getCommerceOrder");
    }

    private static IResult Failure(string code) => CommerceHttpFailure.Result(code);

    private static object ToOfferView(OfferDto offer) => new
    {
        offerId = offer.OfferId,
        tier = offer.Tier == Tier.Shared ? "shared" : "dedicated",
        displayName = offer.DisplayName,
        basePrice = new { amountMinor = offer.BasePrice.AmountMinor, currency = offer.BasePrice.Currency },
        addOns = offer.AddOns.Select(static addOn => new
        {
            code = addOn.Code,
            displayName = addOn.DisplayName,
            price = new { amountMinor = addOn.Price.AmountMinor, currency = addOn.Price.Currency },
        }),
    };

    private static object ToCustomerOrderView(CustomerOrderDto order, LicensingV2.LicenseEnvelope? license) => new
    {
        orderId = order.OrderId,
        subscriptionId = order.SubscriptionId,
        tier = order.Tier == Tier.Shared ? "shared" : "dedicated",
        addOnCodes = order.AddOnCodes,
        total = new { amountMinor = order.Total.AmountMinor, currency = order.Total.Currency },
        status = Status(order.Status),
        revision = order.Revision,
        createdAt = FormatInstant(order.CreatedAt),
        updatedAt = FormatInstant(order.UpdatedAt),
        license = license is null
            ? null
            : new
            {
                document = license.Document,
                keyId = license.KeyId,
                revision = license.Revision,
                expiresAt = FormatInstant(license.ExpiresAt.ToDateTimeOffset()),
            },
    };

    private static int CompareCustomerOrders(CustomerOrderDto left, CustomerOrderDto right)
    {
        var byUpdatedAt = right.UpdatedAt.CompareTo(left.UpdatedAt);
        return byUpdatedAt != 0
            ? byUpdatedAt
            : string.CompareOrdinal(left.OrderId.ToString("D"), right.OrderId.ToString("D"));
    }

    private static string FormatInstant(DateTimeOffset value)
    {
        var text = value.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'", CultureInfo.InvariantCulture);
        return text.Replace(".Z", "Z", StringComparison.Ordinal);
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Style", "IDE0066:Use switch expression", Justification = "Unknown numeric enum values must remain safe.")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Style", "IDE0010:Populate switch", Justification = "Unknown numeric enum values must remain safe.")]
    private static string Status(OrderStatus status)
    {
        switch (status)
        {
            case OrderStatus.PendingApproval:
                return "pendingApproval";
            case OrderStatus.PendingReadiness:
                return "pendingReadiness";
            case OrderStatus.Active:
                return "active";
            case OrderStatus.Rejected:
                return "rejected";
            case OrderStatus.Failed:
                return "failed";
            default:
                return "pendingPayment";
        }
    }

    private static object ToBasketView(BasketDto basket) => new
    {
        selection = basket.Selection is null
            ? null
            : new { offerId = basket.Selection.OfferId, addOnCodes = basket.Selection.AddOnCodes },
        revision = basket.Revision,
        total = basket.Total is null
            ? null
            : new { amountMinor = basket.Total.AmountMinor, currency = basket.Total.Currency },
    };
}
