using SharedKernel.Core.Domain;
using Teck.Cloud.Commerce.Licensing.Domain.Aggregates.LicenseGrants;

namespace Teck.Cloud.Commerce.Licensing.Application.Entitlements.ReadModels;

/// <summary>Tenant-scoped grant projection for license verification.</summary>
public sealed class LicenseGrantReadModel : ReadModelBase<Guid>, ITenantScoped
{
    /// <inheritdoc/>
    public string TenantId { get; set; } = string.Empty;

    /// <summary>Gets or sets the order this grant is bound to.</summary>
    public Guid OrderId { get; set; }

    /// <summary>Gets or sets the subscription this grant is bound to.</summary>
    public Guid SubscriptionId { get; set; }

    /// <summary>Gets or sets the Orders desired entitlement generation this grant answers.</summary>
    public uint DesiredRevision { get; set; }

    /// <summary>Gets or sets the effective database tier recorded in the grant.</summary>
    public LicenseTier Tier { get; set; }

    /// <summary>Gets or sets the canonical, sorted and deduplicated add-on codes.</summary>
    public string CanonicalAddOnCodes { get; set; } = string.Empty;

    /// <summary>Gets or sets the grant lifecycle state.</summary>
    public LicenseGrantState State { get; set; }

    /// <summary>Gets or sets the monotonic signed-license revision for active grants.</summary>
    public uint? LicenseRevision { get; set; }

    /// <summary>Gets or sets the opaque signing key identifier for active grants.</summary>
    public string? KeyId { get; set; }

    /// <summary>Gets or sets the exact signed-document expiry for active grants.</summary>
    public DateTimeOffset? ExpiresAt { get; set; }

    /// <summary>Gets or sets the signed Standard.Licensing XML document for active grants.</summary>
    public string? Document { get; set; }

    /// <summary>Gets the canonical sorted add-on codes.</summary>
    public IReadOnlyList<string> AddOnCodes => CanonicalAddOnCodes.Length == 0
        ? []
        : CanonicalAddOnCodes.Split(',', StringSplitOptions.None);
}
