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

        var offers = new List<CatalogOffer>(options.Offers.Count);
        for (var index = 0; index < options.Offers.Count; index++)
        {
            var offer = ParseOffer(options.Offers[index], index, currency);
            if (offer is not null)
            {
                offers.Add(offer);
            }
        }

        return new CatalogSnapshot(currency, [.. offers]);
    }

    private static CatalogOffer? ParseOffer(CatalogOfferOptions? configured, int index, string currency)
    {
        var label = "CommerceOrders:Catalog:Offers:" + index.ToString(CultureInfo.InvariantCulture);
        var offer = configured ?? throw new InvalidOperationException(label + " is null.");
        if (!TryParseTier(offer.Tier, out var tier))
        {
            // Preserve the established behavior: an offer with an unrecognized
            // tier is skipped without preventing valid offers or order reads.
            return null;
        }

        var family = ProductFamilyId.Create(offer.ProductFamilyId);
        if (family.IsError)
        {
            throw new InvalidOperationException(label + ": ProductFamilyId is missing or invalid.");
        }

        var basePrice = ParsePrice(offer.AmountMinor, currency, label, "base price");
        var addOns = new List<CatalogAddOn>(offer.AddOns.Count);
        for (var addOnIndex = 0; addOnIndex < offer.AddOns.Count; addOnIndex++)
        {
            var addOnLabel = label + ".AddOns:" + addOnIndex.ToString(CultureInfo.InvariantCulture);
            var addOn = offer.AddOns[addOnIndex] ?? throw new InvalidOperationException(addOnLabel + " is null.");
            var price = ParsePrice(addOn.AmountMinor, currency, addOnLabel, "price");
            addOns.Add(new CatalogAddOn(addOn.Code, family.Value, addOn.DisplayName, price));
        }

        return new CatalogOffer(
            offer.OfferId,
            family.Value,
            tier,
            offer.DisplayName,
            basePrice,
            addOns.AsReadOnly());
    }

    private static Money ParsePrice(string? configured, string currency, string label, string description)
    {
        if (!long.TryParse(configured, NumberStyles.Integer, CultureInfo.InvariantCulture, out var amountMinor))
        {
            throw new InvalidOperationException(label + ".AmountMinor must be a valid 64-bit integer.");
        }

        var price = Money.Create(amountMinor, currency);
        return price.IsError
            ? throw new InvalidOperationException(label + ": " + description + " is invalid. " + price.FirstError.Description)
            : price.Value;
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
