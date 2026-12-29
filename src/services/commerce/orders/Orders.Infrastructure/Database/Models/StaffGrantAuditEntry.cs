namespace Teck.Cloud.Commerce.Orders.Infrastructure.Database.Models;

/// <summary>One append-only operator grant or revocation audit record.</summary>
public sealed class StaffGrantAuditEntry
{
    /// <summary>Gets or sets the database identity.</summary>
    public long Id { get; set; }

    /// <summary>Gets or sets the server transaction instant.</summary>
    public DateTimeOffset OccurredAt { get; set; }

    /// <summary>Gets or sets the operator actor identifier.</summary>
    public string Actor { get; set; } = string.Empty;

    /// <summary>Gets or sets the reason or approval reference.</summary>
    public string Reason { get; set; } = string.Empty;

    /// <summary>Gets or sets the audited action.</summary>
    public string Action { get; set; } = string.Empty;

    /// <summary>Gets or sets the exact trusted admin issuer.</summary>
    public string Issuer { get; set; } = string.Empty;

    /// <summary>Gets or sets the immutable staff subject.</summary>
    public string Subject { get; set; } = string.Empty;

    /// <summary>Gets or sets the canonical customer organization UUID.</summary>
    public string TenantId { get; set; } = string.Empty;

    /// <summary>Gets or sets the operation permission name.</summary>
    public string Permission { get; set; } = string.Empty;

    /// <summary>Gets or sets a value indicating whether the assignment changed.</summary>
    public bool Changed { get; set; }
}
