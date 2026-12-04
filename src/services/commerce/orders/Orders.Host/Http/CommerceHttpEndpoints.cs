using System.Text.Json;
using System.Text.Json.Nodes;
using ErrorOr;
using SharedKernel.Core.MultiTenancy;
using SharedKernel.Infrastructure.MultiTenancy;
using Teck.Cloud.Commerce.Contracts;
using Teck.Cloud.Commerce.Orders.Application.Baskets.Features.GetBasket.V1;
using Teck.Cloud.Commerce.Orders.Application.Baskets.Features.PutBasket.V1;
using Teck.Cloud.Commerce.Orders.Application.Catalog.Features.GetCatalog.V1;
using Teck.Cloud.Commerce.Orders.Application.Orders.Responses;
using Teck.Cloud.Commerce.Orders.Domain.Common;
using Wolverine;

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

    private static IResult Failure(string code) =>
        Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: code);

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
