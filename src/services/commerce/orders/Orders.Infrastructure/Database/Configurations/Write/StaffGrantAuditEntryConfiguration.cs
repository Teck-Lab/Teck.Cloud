using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using SharedKernel.Persistence.Database;
using Teck.Cloud.Commerce.Orders.Infrastructure.Database.Models;

namespace Teck.Cloud.Commerce.Orders.Infrastructure.Database.Configurations.Write;

/// <summary>Write mapping for append-only staff-grant operator audit rows.</summary>
public sealed class StaffGrantAuditEntryConfiguration : IWriteModelConfiguration<StaffGrantAuditEntry>
{
    /// <inheritdoc/>
    public void Configure(EntityTypeBuilder<StaffGrantAuditEntry> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        _ = builder.ToTable("StaffGrantAudit", "orders_authorization", table =>
        {
            _ = table.HasCheckConstraint(
                "CK_StaffGrantAudit_Action",
                "\"Action\" IN ('grant', 'revoke')");
            _ = table.HasCheckConstraint(
                "CK_StaffGrantAudit_Actor",
                "char_length(\"Actor\") BETWEEN 1 AND 128");
            _ = table.HasCheckConstraint(
                "CK_StaffGrantAudit_Reason",
                "char_length(\"Reason\") BETWEEN 1 AND 512");
        });
        _ = builder.HasKey(entry => entry.Id);
        _ = builder.Property(entry => entry.Id).UseIdentityByDefaultColumn();
        _ = builder.Property(entry => entry.OccurredAt).HasDefaultValueSql("now()");
        _ = builder.Property(entry => entry.Actor).HasMaxLength(128).IsRequired();
        _ = builder.Property(entry => entry.Reason).HasMaxLength(512).IsRequired();
        _ = builder.Property(entry => entry.Action).HasMaxLength(16).IsRequired();
        _ = builder.Property(entry => entry.Issuer).HasMaxLength(512).IsRequired();
        _ = builder.Property(entry => entry.Subject).HasMaxLength(128).IsRequired();
        _ = builder.Property(entry => entry.TenantId).HasMaxLength(36).IsRequired();
        _ = builder.Property(entry => entry.Permission).HasMaxLength(32).IsRequired();
        _ = builder.HasIndex(entry => new { entry.Issuer, entry.Subject, entry.OccurredAt })
            .HasDatabaseName("IX_StaffGrantAudit_Subject");
    }
}
