namespace Teck.Cloud.Commerce.Orders.Infrastructure.Database.Models;

/// <summary>One explicit Orders-owned staff grant assignment.</summary>
public sealed class StaffGrant
{
    /// <summary>Gets or sets the exact trusted admin issuer.</summary>
    public string Issuer { get; set; } = string.Empty;

    /// <summary>Gets or sets the immutable staff subject.</summary>
    public string Subject { get; set; } = string.Empty;

    /// <summary>Gets or sets the canonical customer organization UUID.</summary>
    public string TenantId { get; set; } = string.Empty;

    /// <summary>Gets or sets the operation permission name.</summary>
    public string Permission { get; set; } = string.Empty;

    /// <summary>Gets or sets when the grant was first recorded.</summary>
    public DateTimeOffset GrantedAt { get; set; }
}
