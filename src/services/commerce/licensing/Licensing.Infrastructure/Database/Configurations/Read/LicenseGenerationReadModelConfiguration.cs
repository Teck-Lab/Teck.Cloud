using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using SharedKernel.Persistence.Database;
using Teck.Cloud.Commerce.Licensing.Application.Entitlements.ReadModels;

namespace Teck.Cloud.Commerce.Licensing.Infrastructure.Database.Configurations.Read;

/// <summary>Maps the LicenseGeneration query projection.</summary>
public sealed class LicenseGenerationReadModelConfiguration : IReadModelConfiguration<LicenseGenerationReadModel>
{
    /// <inheritdoc/>
    public void Configure(EntityTypeBuilder<LicenseGenerationReadModel> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        _ = builder.ToTable("license_generations", "licensing", table => table.ExcludeFromMigrations());
        _ = builder.HasKey(generation => generation.Id);
        _ = builder.Property(generation => generation.Id).HasColumnName("id").ValueGeneratedNever().IsRequired();
        _ = builder.Property(generation => generation.TenantId).HasColumnName("tenant_id").HasMaxLength(64).IsRequired();
        _ = builder.Property(generation => generation.OrderId).HasColumnName("order_id").IsRequired();
        _ = builder.Property(generation => generation.SubscriptionId).HasColumnName("subscription_id").IsRequired();
        _ = builder.Property(generation => generation.DesiredRevision).HasColumnName("desired_revision").HasConversion(value => (long)value, value => (uint)value).IsRequired();
        _ = builder.Property(generation => generation.LicenseRevision).HasColumnName("license_revision").HasConversion(value => (long)value, value => (uint)value).IsRequired();
        _ = builder.Property(generation => generation.IsDeleted).HasColumnName("is_deleted").HasDefaultValue(value: false).IsRequired();

        _ = builder.Ignore(generation => generation.CreatedAt);
        _ = builder.Ignore(generation => generation.CreatedBy);
        _ = builder.Ignore(generation => generation.UpdatedOn);
        _ = builder.Ignore(generation => generation.UpdatedBy);
        _ = builder.Ignore(generation => generation.DeletedOn);
        _ = builder.Ignore(generation => generation.DeletedBy);
    }
}
