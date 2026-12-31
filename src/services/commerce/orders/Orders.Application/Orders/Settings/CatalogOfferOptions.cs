namespace Teck.Cloud.Commerce.Orders.Application.Orders.Settings;

/// <summary>One configured catalog offer.</summary>
public sealed class CatalogOfferOptions
{
    /// <summary>Gets or sets the opaque offer id.</summary>
    public string OfferId { get; set; } = string.Empty;

    /// <summary>Gets or sets the explicit product family classification.</summary>
    public string? ProductFamilyId { get; set; }

    /// <summary>Gets or sets the offering tier name.</summary>
    public string Tier { get; set; } = string.Empty;

    /// <summary>Gets or sets the display name.</summary>
    public string DisplayName { get; set; } = string.Empty;

    /// <summary>Gets or sets the configured base monthly price in minor units.</summary>
    /// <remarks>Kept as text so non-numeric or out-of-range values fail validation instead of being dropped by configuration binding.</remarks>
    public string? AmountMinor { get; set; }

    /// <summary>Gets the optional add-ons.</summary>
    public IList<CatalogAddOnOptions> AddOns { get; } = [];
}
