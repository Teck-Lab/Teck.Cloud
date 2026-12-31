using Teck.Cloud.Commerce.Orders.Domain.Common;

namespace Teck.Cloud.Commerce.Orders.Application.Catalog;

/// <summary>An advertised offer.</summary>
/// <param name="OfferId">The opaque offer id.</param>
/// <param name="ProductFamilyId">The validated opaque product family id.</param>
/// <param name="Tier">The tier.</param>
/// <param name="DisplayName">The display name.</param>
/// <param name="BasePrice">The validated monthly base price.</param>
/// <param name="AddOns">The advertised add-ons.</param>
public sealed record CatalogOffer(
    string OfferId,
    ProductFamilyId ProductFamilyId,
    Tier Tier,
    string DisplayName,
    Money BasePrice,
    IReadOnlyList<CatalogAddOn> AddOns);
