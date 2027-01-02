using System.Globalization;
using Microsoft.Extensions.Options;
using Teck.Cloud.Commerce.Orders.Application.Orders.Settings;
using Teck.Cloud.Commerce.Orders.Domain.Common;

namespace Teck.Cloud.Commerce.Orders.Application.Orders.Identity;

/// <summary>
/// Resolves a legacy order's family only from its saved value or an exact,
/// unambiguous, versioned historical provenance entry.
/// </summary>
public sealed class OrderProductFamilyHistory
{
    private readonly ProvenanceEntry[] entries;

    /// <summary>Initializes a new instance of the <see cref="OrderProductFamilyHistory"/> class.</summary>
    /// <param name="options">The composition-selected historical map.</param>
    public OrderProductFamilyHistory(IOptions<OrderProductFamilyHistoryOptions> options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var value = options.Value;
        entries = Parse(value);
        Version = entries.Length == 0 ? null : value.Version;
    }

    /// <summary>Gets the configured map version, or null when no map is configured.</summary>
    public string? Version { get; }

    /// <summary>Resolves the family for a persisted order purchase fact.</summary>
    /// <param name="savedProductFamilyId">The immutable captured family, when present.</param>
    /// <param name="offerId">The saved opaque offer id.</param>
    /// <param name="tier">The saved tier.</param>
    /// <param name="createdAt">The persisted order creation instant.</param>
    /// <returns>The proven family, or null when evidence is absent, ambiguous or contradictory.</returns>
    public string? Resolve(string? savedProductFamilyId, string offerId, Tier tier, DateTimeOffset createdAt)
    {
        if (!string.IsNullOrWhiteSpace(savedProductFamilyId))
        {
            return savedProductFamilyId;
        }

        if (entries.Length == 0 || string.IsNullOrEmpty(offerId))
        {
            return null;
        }

        ProductFamilyId? resolved = null;
        foreach (var entry in entries)
        {
            if (entry.Tier != tier
                || !string.Equals(entry.OfferId, offerId, StringComparison.Ordinal)
                || createdAt < entry.EffectiveFrom
                || createdAt >= entry.EffectiveTo)
            {
                continue;
            }

            if (resolved?.Equals(entry.ProductFamilyId) is false)
            {
                return null;
            }

            resolved = entry.ProductFamilyId;
        }

        return resolved?.Value;
    }

    /// <summary>Validates the bound historical map before the host serves requests.</summary>
    /// <param name="value">The bound options.</param>
    /// <exception cref="InvalidOperationException">The configured map is incomplete or ambiguous.</exception>
    internal static void Validate(OrderProductFamilyHistoryOptions value) => _ = Parse(value);

    private static ProvenanceEntry[] Parse(OrderProductFamilyHistoryOptions value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Entries.Count == 0)
        {
            return [];
        }

        if (string.IsNullOrWhiteSpace(value.Version))
        {
            throw new InvalidOperationException("CommerceOrders:ProductFamilyHistory requires a nonblank version when entries are configured.");
        }

        var parsed = new ProvenanceEntry[value.Entries.Count];
        for (var index = 0; index < value.Entries.Count; index++)
        {
            var label = "ProductFamilyHistory entry " + index.ToString(CultureInfo.InvariantCulture);
            var entry = value.Entries[index] ?? throw new InvalidOperationException(label + " is null.");
            var family = ProductFamilyId.Create(entry.ProductFamilyId);
            if (string.IsNullOrWhiteSpace(entry.OfferId)
                || entry.OfferId.Length > 64
                || !entry.Tier.HasValue
                || !Enum.IsDefined(entry.Tier.Value)
                || family.IsError
                || !entry.EffectiveFrom.HasValue
                || !entry.EffectiveTo.HasValue
                || entry.EffectiveFrom.Value >= entry.EffectiveTo.Value
                || string.IsNullOrWhiteSpace(entry.Source))
            {
                throw new InvalidOperationException(
                    label + " requires OfferId, exact Tier, valid ProductFamilyId, explicit EffectiveFrom < EffectiveTo and Source.");
            }

            parsed[index] = new ProvenanceEntry(
                entry.OfferId,
                entry.Tier.Value,
                family.Value,
                entry.EffectiveFrom.Value,
                entry.EffectiveTo.Value);
        }

        return parsed;
    }

    private sealed record ProvenanceEntry(
        string OfferId,
        Tier Tier,
        ProductFamilyId ProductFamilyId,
        DateTimeOffset EffectiveFrom,
        DateTimeOffset EffectiveTo);
}
