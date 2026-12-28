using Teck.Cloud.Commerce.Orders.Domain.Common;

namespace Teck.Cloud.Commerce.Orders.Application.Orders.Settings;

/// <summary>One exact historical product-family provenance fact.</summary>
public sealed class OrderProductFamilyHistoryEntryOptions
{
    /// <summary>Gets or sets the opaque offer id.</summary>
    public string OfferId { get; set; } = string.Empty;

    /// <summary>Gets or sets the purchased tier, or null when omitted.</summary>
    public Tier? Tier { get; set; }

    /// <summary>Gets or sets the historical product family.</summary>
    public string ProductFamilyId { get; set; } = string.Empty;

    /// <summary>Gets or sets the explicit inclusive start of the effective purchase-time interval.</summary>
    public DateTimeOffset? EffectiveFrom { get; set; }

    /// <summary>Gets or sets the explicit exclusive end of the effective purchase-time interval.</summary>
    public DateTimeOffset? EffectiveTo { get; set; }

    /// <summary>Gets or sets the authoritative provenance source record.</summary>
    public string Source { get; set; } = string.Empty;
}
