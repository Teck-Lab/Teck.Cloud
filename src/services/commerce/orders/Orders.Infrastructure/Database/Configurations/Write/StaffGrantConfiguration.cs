using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using SharedKernel.Persistence.Database;
using Teck.Cloud.Commerce.Orders.Infrastructure.Database.Models;

namespace Teck.Cloud.Commerce.Orders.Infrastructure.Database.Configurations.Write;

/// <summary>Write mapping for explicit staff grants in the dedicated authorization schema.</summary>
public sealed class StaffGrantConfiguration : IWriteModelConfiguration<StaffGrant>
{
    /// <inheritdoc/>
    public void Configure(EntityTypeBuilder<StaffGrant> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        _ = builder.ToTable("StaffGrants", "orders_authorization", table =>
        {
            _ = table.HasCheckConstraint(
                "CK_StaffGrants_Issuer",
                "char_length(\"Issuer\") BETWEEN 1 AND 512");
            _ = table.HasCheckConstraint(
                "CK_StaffGrants_Subject",
                "char_length(\"Subject\") BETWEEN 1 AND 128");
            _ = table.HasCheckConstraint(
                "CK_StaffGrants_TenantId",
                "\"TenantId\" ~ '^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$'");
            _ = table.HasCheckConstraint(
                "CK_StaffGrants_Permission",
                "\"Permission\" IN ('CommerceOrdersRead', 'CommerceOrdersDecide', 'CommercePlacementRecord')");
        });
        _ = builder.HasKey(grant => new { grant.Issuer, grant.Subject, grant.TenantId, grant.Permission });
        _ = builder.Property(grant => grant.Issuer).HasMaxLength(512).IsRequired();
        _ = builder.Property(grant => grant.Subject).HasMaxLength(128).IsRequired();
        _ = builder.Property(grant => grant.TenantId).HasMaxLength(36).IsRequired();
        _ = builder.Property(grant => grant.Permission).HasMaxLength(32).IsRequired();
        _ = builder.Property(grant => grant.GrantedAt).HasDefaultValueSql("now()");
        _ = builder.HasIndex(grant => new { grant.Issuer, grant.Subject, grant.Permission })
            .HasDatabaseName("IX_StaffGrants_Issuer_Subject_Permission");
    }
}
