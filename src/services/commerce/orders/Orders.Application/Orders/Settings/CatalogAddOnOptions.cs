namespace Teck.Cloud.Commerce.Orders.Application.Orders.Settings;

/// <summary>One optional priced add-on.</summary>
public sealed class CatalogAddOnOptions
{
    /// <summary>Gets or sets the add-on code.</summary>
    public string Code { get; set; } = string.Empty;

    /// <summary>Gets or sets the display name.</summary>
    public string DisplayName { get; set; } = string.Empty;

    /// <summary>Gets or sets the configured monthly price in minor units.</summary>
    /// <remarks>Kept as text so non-numeric or out-of-range values fail validation instead of being dropped by configuration binding.</remarks>
    public string? AmountMinor { get; set; }
}
