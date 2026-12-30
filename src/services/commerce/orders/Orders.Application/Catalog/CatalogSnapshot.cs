using System.Globalization;
using Teck.Cloud.Commerce.Orders.Application.Orders.Settings;
using Teck.Cloud.Commerce.Orders.Domain.Common;

namespace Teck.Cloud.Commerce.Orders.Application.Catalog;

/// <summary>The immutable validated catalog configuration snapshot.</summary>
public sealed class CatalogSnapshot
{
    private CatalogSnapshot(string currency, CatalogOffer[] offers)
    {
        Currency = currency;
        Offers = Array.AsReadOnly(offers);
    }

    /// <summary>Gets the validated uppercase ISO 4217 currency.</summary>
    public string Currency { get; }

    /// <summary>Gets the configured offers in declaration order.</summary>
    public IReadOnlyList<CatalogOffer> Offers { get; }

    /// <summary>Validates the bound catalog configuration before the host serves requests.</summary>
    /// <param name="options">The bound options.</param>
    /// <exception cref="InvalidOperationException">The configured catalog is invalid.</exception>
    internal static void Validate(CatalogOptions options) => _ = Parse(options);

    internal static CatalogSnapshot Parse(CatalogOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var currency = options.Currency ?? string.Empty;
        if (Money.Create(1, currency).IsError)
        {
            throw new InvalidOperationException("CommerceOrders:Catalog:Currency must be a three-letter uppercase ISO 4217 code.");
        }

        var offers = new CatalogOffer[options.Offers.Count];
        for (var index = 0; index < options.Offers.Count; index++)
        {
            var label = "CommerceOrders:Catalog:Offers:" + index.ToString(CultureInfo.InvariantCulture);
            var offer = options.Offers[index] ?? throw new InvalidOperationException(label + " is null.");
            var family = ProductFamilyId.Create(offer.ProductFamilyId);
            if (family.IsError)
            {
                throw new InvalidOperationException(label + ": ProductFamilyId is missing or invalid.");
            }

            if (!TryParseTier(offer.Tier, out var tier))
            {
                throw new InvalidOperationException(label + ": Tier must be shared or dedicated.");
            }

            var basePrice = Money.Create(offer.AmountMinor, currency);
            if (basePrice.IsError)
            {
                throw new InvalidOperationException(label + ": base price is invalid. " + basePrice.FirstError.Description);
            }

            var addOns = new CatalogAddOn[offer.AddOns.Count];
            for (var addOnIndex = 0; addOnIndex < offer.AddOns.Count; addOnIndex++)
            {
                var addOnLabel = label + ".AddOns:" + addOnIndex.ToString(CultureInfo.InvariantCulture);
                var addOn = offer.AddOns[addOnIndex] ?? throw new InvalidOperationException(addOnLabel + " is null.");
                var price = Money.Create(addOn.AmountMinor, currency);
                if (price.IsError)
                {
                    throw new InvalidOperationException(addOnLabel + ": price is invalid. " + price.FirstError.Description);
                }

                addOns[addOnIndex] = new CatalogAddOn(addOn.Code, family.Value, addOn.DisplayName, price.Value);
            }

            offers[index] = new CatalogOffer(
                offer.OfferId,
                family.Value,
                tier,
                offer.DisplayName,
                basePrice.Value,
                Array.AsReadOnly(addOns));
        }

        return new CatalogSnapshot(currency, offers);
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
}
