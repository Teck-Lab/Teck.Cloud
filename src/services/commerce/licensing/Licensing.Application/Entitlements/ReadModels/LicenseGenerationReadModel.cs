using SharedKernel.Core.Domain;

namespace Teck.Cloud.Commerce.Licensing.Application.Entitlements.ReadModels;

/// <summary>Tenant-scoped generation projection for entitlement lookups.</summary>
public sealed class LicenseGenerationReadModel : ReadModelBase<Guid>, ITenantScoped
{
    /// <inheritdoc/>
    public string TenantId { get; set; } = string.Empty;

    /// <summary>Gets or sets the bound order.</summary>
    public Guid OrderId { get; set; }

    /// <summary>Gets or sets the bound subscription.</summary>
    public Guid SubscriptionId { get; set; }

    /// <summary>Gets or sets the highest accepted Orders desired generation; zero before the first snapshot.</summary>
    public uint DesiredRevision { get; set; }

    /// <summary>Gets or sets the last issued signed-license revision; zero before the first active grant.</summary>
    public uint LicenseRevision { get; set; }
}
