using System.Text.Json;
using ErrorOr;
using SharedKernel.Core.MultiTenancy;
using SharedKernel.Infrastructure.MultiTenancy;
using Teck.Cloud.Commerce.Contracts;
using Teck.Cloud.Commerce.Orders.Application.Catalog.Features.GetCatalog.V1;
using Teck.Cloud.Commerce.Orders.Application.Orders.Responses;
using Teck.Cloud.Commerce.Orders.Domain.Common;
using Wolverine;

namespace Teck.Cloud.Commerce.Orders.Host.Http;

/// <summary>Orders-owned customer HTTP endpoints.</summary>
public static class CommerceHttpEndpoints
{
    /// <summary>Maps the server-priced catalog endpoint onto the existing application bus.</summary>
    /// <param name="app">The Orders host.</param>
    public static void MapCommerceCatalog(this WebApplication app)
    {
        _ = app.MapGet(
                "/v1/commerce/catalog",
                async (IMessageBus bus, OperationContext operation, CancellationToken cancellationToken) =>
                {
                    var tenant = operation.Scope.TenantId
                        ?? throw new InvalidOperationException("The customer operation scope is not initialized.");
                    var result = await bus.InvokeForTenantAsync<ErrorOr<IReadOnlyList<OfferDto>>>(
                        tenant,
                        new GetCatalogQuery(tenant),
                        cancellationToken).ConfigureAwait(false);
                    if (result.IsError)
                    {
                        return Results.Problem(
                            statusCode: StatusCodes.Status400BadRequest,
                            title: result.FirstError.Code);
                    }

                    var offers = result.Value.Select(static offer => new
                    {
                        offerId = offer.OfferId,
                        tier = offer.Tier == Tier.Shared ? "shared" : "dedicated",
                        displayName = offer.DisplayName,
                        basePrice = new
                        {
                            amountMinor = offer.BasePrice.AmountMinor,
                            currency = offer.BasePrice.Currency,
                        },
                        addOns = offer.AddOns.Select(static addOn => new
                        {
                            code = addOn.Code,
                            displayName = addOn.DisplayName,
                            price = new
                            {
                                amountMinor = addOn.Price.AmountMinor,
                                currency = addOn.Price.Currency,
                            },
                        }),
                    });
                    return Results.Json(
                        new { offers },
                        new JsonSerializerOptions(JsonSerializerDefaults.Web));
                })
            .RequireAuthorization(CommerceAuth.CustomerPolicy)
            .WithMetadata(OperationScope.Tenant)
            .WithName("getCommerceCatalog");
    }
}
