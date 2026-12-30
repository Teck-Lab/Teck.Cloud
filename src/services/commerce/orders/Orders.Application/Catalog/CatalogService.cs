using ErrorOr;
using Teck.Cloud.Commerce.Orders.Application.Orders.Ports;
using Teck.Cloud.Commerce.Orders.Domain.Aggregates.Baskets;
using Teck.Cloud.Commerce.Orders.Domain.Common;

namespace Teck.Cloud.Commerce.Orders.Application.Catalog;

/// <summary>Server-owned catalog advertisement and pricing.</summary>
public sealed class CatalogService
{
    private const string ReplicaAddOn = "replicaReadAccess";

    private readonly CatalogSnapshot catalog;
    private readonly IPlacementProbe placement;

    /// <summary>Initializes a new instance of the <see cref="CatalogService"/> class.</summary>
    /// <param name="catalog">The validated immutable catalog snapshot.</param>
    /// <param name="placement">The configured allowlisted placements.</param>
    public CatalogService(CatalogSnapshot catalog, IPlacementProbe placement)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(placement);
        this.catalog = catalog;
        this.placement = placement;
    }

    /// <summary>Lists only currently eligible and backed offers.</summary>
    /// <param name="tenantId">The authenticated tenant.</param>
    /// <returns>The advertised offers.</returns>
    public IReadOnlyList<CatalogOffer> GetOffers(string tenantId)
    {
        var dedicated = false;
        var replica = false;
        if (Guid.TryParse(tenantId, out var tenant))
        {
            foreach (var registration in placement.Registrations)
            {
                if (registration.DedicatedTenantId == tenant
                    && string.Equals(registration.Tier, "dedicated", StringComparison.OrdinalIgnoreCase))
                {
                    dedicated = true;
                    if (registration.ReplicaConfigured)
                    {
                        replica = true;
                        break;
                    }
                }
            }
        }

        var advertised = new List<CatalogOffer>();
        foreach (var offer in catalog.Offers)
        {
            if (offer.Tier == Tier.Dedicated && !dedicated)
            {
                continue;
            }

            var addOns = offer.Tier == Tier.Dedicated && replica
                ? offer.AddOns.Where(static addOn => string.Equals(addOn.Code, ReplicaAddOn, StringComparison.Ordinal)).ToArray()
                : [];
            advertised.Add(offer with { AddOns = addOns });
        }

        return advertised;
    }

    /// <summary>Resolves and prices a canonical selection against the advertised catalog.</summary>
    /// <param name="selection">The canonical selection.</param>
    /// <param name="tenantId">The authenticated tenant.</param>
    /// <returns>The priced selection, or a stable error.</returns>
    public ErrorOr<ResolvedSelection> Resolve(BasketSelection selection, string tenantId)
    {
        ArgumentNullException.ThrowIfNull(selection);
        var offer = GetOffers(tenantId).FirstOrDefault(candidate => string.Equals(candidate.OfferId, selection.OfferId, StringComparison.Ordinal));
        if (offer is null)
        {
            return BasketErrors.UnsupportedOption;
        }

        var lines = new List<BillingPriceLine>
        {
            new(offer.OfferId, offer.BasePrice.AmountMinor, catalog.Currency, "month", 1),
        };
        var total = offer.BasePrice.AmountMinor;
        foreach (var code in selection.AddOnCodes)
        {
            var addOn = offer.AddOns.FirstOrDefault(candidate => string.Equals(candidate.Code, code, StringComparison.Ordinal));
            if (addOn is null)
            {
                return BasketErrors.UnsupportedOption;
            }

            lines.Add(new BillingPriceLine(addOn.Code, addOn.Price.AmountMinor, catalog.Currency, "month", 1));
            total = checked(total + addOn.Price.AmountMinor);
        }

        var money = Money.Create(total, catalog.Currency);
        return money.IsError
            ? money.FirstError
            : new ResolvedSelection(offer.Tier, offer.ProductFamilyId, money.Value, new BillingPrice(offer.OfferId, TierName(offer.Tier), lines));
    }

    private static string TierName(Tier tier) => tier == Tier.Dedicated ? "dedicated" : "shared";
}
