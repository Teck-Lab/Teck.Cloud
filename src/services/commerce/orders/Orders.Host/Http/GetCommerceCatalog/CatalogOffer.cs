using Teck.Cloud.Commerce.Orders.Application.Orders.Responses;

namespace Teck.Cloud.Commerce.Orders.Host.Http.GetCommerceCatalog;

/// <summary>Public representation of an offer with its stable tier name.</summary>
/// <param name="OfferId">Offer identifier.</param>
/// <param name="Tier">The shared or dedicated tier.</param>
/// <param name="DisplayName">Display label.</param>
/// <param name="BasePrice">Base price in minor currency units.</param>
/// <param name="AddOns">Available add-ons with their prices.</param>
public sealed record CatalogOffer(string OfferId, string Tier, string DisplayName, MoneyDto BasePrice, IReadOnlyList<AddOnDto> AddOns)
{
    internal static CatalogOffer From(OfferDto offer) =>
        new(offer.OfferId, offer.Tier == Domain.Common.Tier.Shared ? "shared" : "dedicated", offer.DisplayName, offer.BasePrice, offer.AddOns);
}
