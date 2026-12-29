using ErrorOr;
using Microsoft.Extensions.Options;
using Teck.Cloud.Commerce.Orders.Application.Orders.Ports;
using Teck.Cloud.Commerce.Orders.Application.Orders.Settings;
using Teck.Cloud.Commerce.Orders.Domain.Aggregates.Baskets;
using Teck.Cloud.Commerce.Orders.Domain.Common;

namespace Teck.Cloud.Commerce.Orders.Application.Catalog;

/// <summary>Server-owned catalog advertisement and pricing.</summary>
/// <param name="options">The bound catalog configuration.</param>
/// <param name="placement">The configured allowlisted placements.</param>
public sealed class CatalogService(IOptions<CatalogOptions> options, IPlacementProbe placement)
{
    private const string ReplicaAddOn = "replicaReadAccess";

    /// <summary>Lists only currently configured and backed offers.</summary>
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
        foreach (var offer in options.Value.Offers)
        {
            if (!TryParseTier(offer.Tier, out var tier)
                || !TryResolveFamily(offer.ProductFamilyId, out var family)
                || string.IsNullOrWhiteSpace(offer.OfferId)
                || string.IsNullOrWhiteSpace(offer.DisplayName)
                || offer.AmountMinor <= 0)
            {
                continue;
            }

            if (tier == Tier.Dedicated && !dedicated)
            {
                continue;
            }

            var addOns = new List<CatalogAddOn>();
            foreach (var addOn in offer.AddOns)
            {
                if (!string.Equals(addOn.Code, ReplicaAddOn, StringComparison.Ordinal)
                    || tier != Tier.Dedicated
                    || !replica
                    || string.IsNullOrWhiteSpace(addOn.DisplayName)
                    || addOn.AmountMinor <= 0)
                {
                    continue;
                }

                addOns.Add(new CatalogAddOn(addOn.Code, family, addOn.DisplayName, addOn.AmountMinor));
            }

            advertised.Add(new CatalogOffer(offer.OfferId, family, tier, offer.DisplayName, offer.AmountMinor, options.Value.Currency, addOns));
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
            new(offer.OfferId, offer.AmountMinor, options.Value.Currency, "month", 1),
        };
        var total = offer.AmountMinor;
        foreach (var code in selection.AddOnCodes)
        {
            var addOn = offer.AddOns.FirstOrDefault(candidate => string.Equals(candidate.Code, code, StringComparison.Ordinal));
            if (addOn is null)
            {
                return BasketErrors.UnsupportedOption;
            }

            lines.Add(new BillingPriceLine(addOn.Code, addOn.AmountMinor, options.Value.Currency, "month", 1));
            total = checked(total + addOn.AmountMinor);
        }

        var money = Money.Create(total, options.Value.Currency);
        return money.IsError
            ? money.FirstError
            : new ResolvedSelection(offer.Tier, offer.ProductFamilyId, money.Value, new BillingPrice(offer.OfferId, TierName(offer.Tier), lines));
    }

    /// <summary>
    /// Compatibility for the current PostgreSQL-only catalog source: only this
    /// configured catalog treats an omitted family as postgresql. Future product
    /// integrations must bind an explicit family instead of relying on this default.
    /// </summary>
    /// <param name="configured">The configured family, or null/empty for the legacy default.</param>
    /// <param name="family">The resolved valid family.</param>
    /// <returns>Whether the resulting family matches the opaque contract.</returns>
    private static bool TryResolveFamily(string? configured, out string family)
    {
        family = string.IsNullOrEmpty(configured) ? "postgresql" : configured;
        return ProductFamilyIds.IsValid(family);
    }

    private static bool TryParseTier(string? value, out Tier tier)
    {
        if (string.Equals(value, "shared", StringComparison.OrdinalIgnoreCase))
        {
            tier = Tier.Shared;
            return true;
        }

        if (string.Equals(value, "dedicated", StringComparison.OrdinalIgnoreCase))
        {
            tier = Tier.Dedicated;
            return true;
        }

        tier = default;
        return false;
    }

    private static string TierName(Tier tier) => tier == Tier.Dedicated ? "dedicated" : "shared";
}
