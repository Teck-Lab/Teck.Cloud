namespace Teck.Cloud.Commerce.Orders.Application.Orders.Settings;

/// <summary>
/// Explicit versioned historical provenance for legacy order rows without a
/// captured family. The map is absent by default and never synthesized from
/// current catalog or display data.
/// </summary>
public sealed class OrderProductFamilyHistoryOptions
{
    /// <summary>Gets or sets the configured provenance-map version.</summary>
    public string Version { get; set; } = string.Empty;

    /// <summary>Gets the explicitly proven historical family entries.</summary>
    public IList<OrderProductFamilyHistoryEntryOptions> Entries { get; } = [];
}
