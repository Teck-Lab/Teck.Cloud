using ErrorOr;
using SharedKernel.Core.Database;
using Teck.Cloud.Commerce.Contracts;
using Teck.Cloud.Commerce.Orders.Application.Orders.ReadModels;
using Teck.Cloud.Commerce.Orders.Application.Orders.Responses;
using Wolverine.Attributes;

namespace Teck.Cloud.Commerce.Orders.Application.Catalog.Features.GetCatalog.V1;

/// <summary>Catalog query handler.</summary>
[NonTransactional]
public static class GetCatalogHandler
{
    /// <summary>Projects the advertised catalog.</summary>
    /// <param name="query">The query.</param>
    /// <param name="orders">An unused read dependency retained by the query-handler contract.</param>
    /// <param name="catalog">The server catalog.</param>
    /// <param name="cancellationToken">Operation cancellation.</param>
    /// <returns>The advertised offers.</returns>
    public static Task<ErrorOr<IReadOnlyList<OfferDto>>> HandleAsync(
        GetCatalogQuery query,
        IGenericReadRepository<OrderReadModel, Guid> orders,
        CatalogService catalog,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(catalog);
        cancellationToken.ThrowIfCancellationRequested();
        _ = orders;
        IReadOnlyList<OfferDto> offers = [
            .. catalog.GetOffers(query.TenantId).Select(static offer => new OfferDto(
                offer.OfferId,
                offer.ProductFamilyId.Value,
                offer.Tier,
                offer.DisplayName,
                new MoneyDto(offer.BasePrice.AmountMinor, offer.BasePrice.Currency),
                [
                    .. offer.AddOns.Select(static addOn => new AddOnDto(
                        addOn.Code,
                        addOn.ProductFamilyId.Value,
                        addOn.DisplayName,
                        new MoneyDto(addOn.Price.AmountMinor, addOn.Price.Currency))),
                ])),
        ];
        return offers.Count == 0
            ? Task.FromResult<ErrorOr<IReadOnlyList<OfferDto>>>(
                Error.Failure(CommerceErrorCodes.DependencyUnavailable, "No catalog offers are available for this tenant."))
            : ErrorOrFactory.FromAsync(offers);
    }
}
