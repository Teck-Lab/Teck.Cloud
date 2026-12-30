using System.Collections.ObjectModel;
using System.Globalization;
using ErrorOr;
using Teck.Cloud.Commerce.Contracts;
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

    /// <summary>Gets configured offers in declaration order, excluding unrecognized tiers.</summary>
    public IReadOnlyList<CatalogOffer> Offers { get; }

    /// <summary>Builds one immutable validated snapshot from the configured catalog options.</summary>
    /// <param name="options">The bound catalog configuration.</param>
    /// <returns>The immutable snapshot, or safe validation errors for configured catalog data.</returns>
    public static ErrorOr<CatalogSnapshot> Create(CatalogOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var currency = options.Currency ?? string.Empty;
        if (Money.Create(1, currency).IsError)
        {
            return Invalid("CommerceOrders:Catalog:Currency must be a three-letter uppercase ISO 4217 code.");
        }

        var errors = new List<Error>();
        var offers = new List<CatalogOffer>(options.Offers.Count);
        for (var index = 0; index < options.Offers.Count; index++)
        {
            var offer = BuildOffer(options.Offers[index], index, currency, errors);
            if (offer is not null)
            {
                offers.Add(offer);
            }
        }

        return errors.Count > 0 ? errors : new CatalogSnapshot(currency, [.. offers]);
    }

    private static CatalogOffer? BuildOffer(
        CatalogOfferOptions? configured,
        int index,
        string currency,
        List<Error> errors)
    {
        var label = "CommerceOrders:Catalog:Offers:" + index.ToString(CultureInfo.InvariantCulture);
        if (configured is null)
        {
            errors.Add(Invalid(label + " is null."));
            return null;
        }

        var start = errors.Count;
        if (string.IsNullOrWhiteSpace(configured.OfferId))
        {
            errors.Add(Invalid(label + ": OfferId must not be blank."));
        }

        if (string.IsNullOrWhiteSpace(configured.DisplayName))
        {
            errors.Add(Invalid(label + ": DisplayName must not be blank."));
        }

        var tierPresent = !string.IsNullOrWhiteSpace(configured.Tier);
        if (!tierPresent)
        {
            errors.Add(Invalid(label + ": Tier must not be blank."));
        }

        var tier = default(Tier);
        var tierKnown = tierPresent && TryParseTier(configured.Tier, out tier);
        var family = ProductFamilyId.Create(configured.ProductFamilyId);
        if (family.IsError)
        {
            errors.Add(Invalid(label + ": ProductFamilyId is missing or invalid."));
        }

        var basePrice = ParsePrice(configured.AmountMinor, currency, label, "base price", errors);
        var addOns = BuildAddOns(configured.AddOns ?? [], label, family.IsError ? null : family.Value, currency, errors);
        return errors.Count != start || !tierKnown
            ? null
            : new CatalogOffer(
                configured.OfferId,
                family.Value,
                tier,
                configured.DisplayName,
                basePrice!,
                addOns);
    }

    private static ReadOnlyCollection<CatalogAddOn> BuildAddOns(
        IList<CatalogAddOnOptions> configured,
        string label,
        ProductFamilyId? family,
        string currency,
        List<Error> errors)
    {
        var result = new List<CatalogAddOn>(configured.Count);
        for (var index = 0; index < configured.Count; index++)
        {
            var addOnLabel = label + ".AddOns:" + index.ToString(CultureInfo.InvariantCulture);
            var addOn = configured[index];
            if (addOn is null)
            {
                errors.Add(Invalid(addOnLabel + " is null."));
                continue;
            }

            var start = errors.Count;
            if (string.IsNullOrWhiteSpace(addOn.Code))
            {
                errors.Add(Invalid(addOnLabel + ": Code must not be blank."));
            }

            if (string.IsNullOrWhiteSpace(addOn.DisplayName))
            {
                errors.Add(Invalid(addOnLabel + ": DisplayName must not be blank."));
            }

            var price = ParsePrice(addOn.AmountMinor, currency, addOnLabel, "price", errors);
            if (errors.Count == start && price is not null && family is not null)
            {
                result.Add(new CatalogAddOn(addOn.Code, family, addOn.DisplayName, price));
            }
        }

        return Array.AsReadOnly(result.ToArray());
    }

    private static Money? ParsePrice(
        string? configured,
        string currency,
        string label,
        string description,
        List<Error> errors)
    {
        if (!long.TryParse(configured, NumberStyles.Integer, CultureInfo.InvariantCulture, out var amountMinor))
        {
            errors.Add(Invalid(label + ".AmountMinor must be a valid 64-bit integer."));
            return null;
        }

        var price = Money.Create(amountMinor, currency);
        if (price.IsError)
        {
            errors.Add(Invalid(label + ": " + description + " is invalid. " + price.FirstError.Description));
            return null;
        }

        return price.Value;
    }

    private static Error Invalid(string description) =>
        Error.Validation(CommerceErrorCodes.InvalidRequest, description);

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
