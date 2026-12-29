using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using SharedKernel.Persistence.Database;
using Teck.Cloud.Commerce.Orders.Domain.Aggregates.Orders;

namespace Teck.Cloud.Commerce.Orders.Infrastructure.Database.Configurations.Write;

/// <summary>Write mapping for the authoritative order.</summary>
public sealed class OrderConfiguration : IWriteModelConfiguration<Order>
{
    /// <inheritdoc/>
    public void Configure(EntityTypeBuilder<Order> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        _ = builder.ToTable("Orders", "orders");
        _ = builder.HasKey(order => order.Id);
        _ = builder.Property(order => order.TenantId).HasMaxLength(64).IsRequired();
        _ = builder.Property(order => order.SubjectId).HasMaxLength(128).IsRequired();
        ConfigureIdentity(builder);
        _ = builder.Property(order => order.AddOnCodesCsv).HasMaxLength(1024).IsRequired();
        _ = builder.Property(order => order.Currency).HasMaxLength(3).IsRequired();
        _ = builder.Property(order => order.Revision).IsConcurrencyToken();

        // The checkout lease token is the database fence for a stale cleanup:
        // every order update carries the loaded token, so a successor's lease
        // is never overwritten by a claim that no longer owns it.
        _ = builder.Property(order => order.CheckoutLeaseToken).IsConcurrencyToken();
        _ = builder.Property(order => order.SortKey).HasMaxLength(36).IsRequired();
        _ = builder.Property(order => order.ProviderIdempotencyKey).HasMaxLength(128).IsRequired();
        _ = builder.Property(order => order.CheckoutProviderSessionId).HasMaxLength(256);
        _ = builder.Property(order => order.CheckoutUrl).HasMaxLength(2048);
        ConfigureCheckoutTimestamps(builder);
        _ = builder.Property(order => order.CheckoutLastErrorCategory).HasMaxLength(64);
        _ = builder.Property(order => order.CheckoutProviderMode).HasMaxLength(16);
        _ = builder.Property(order => order.CheckoutRecoveryCursor).HasMaxLength(256);
        _ = builder.Property(order => order.CheckoutRecoverySessionId).HasMaxLength(256);
        _ = builder.Property(order => order.CheckoutRecoverySubscriptionId).HasMaxLength(256);
        _ = builder.Property(order => order.ProviderAccountId).HasMaxLength(128);
        _ = builder.Property(order => order.ProviderSubscriptionId).HasMaxLength(256);
        _ = builder.Property(order => order.ProviderInvoiceId).HasMaxLength(256);
        _ = builder.Property(order => order.ProviderChargeId).HasMaxLength(256);
        _ = builder.Property(order => order.ProviderPaymentIntentId).HasMaxLength(256);
        _ = builder.Property(order => order.ProviderMode).HasMaxLength(16);
        _ = builder.Property(order => order.VerifiedPriceKey).HasMaxLength(2048);
        _ = builder.Property(order => order.PaymentObservedAt).IsConcurrencyToken();
        _ = builder.Property(order => order.PaymentFenceVersion).IsConcurrencyToken();
        _ = builder.Property(order => order.CatalogPriceSnapshot).HasMaxLength(4096).IsRequired();
        _ = builder.Property(order => order.VerifiedPriceSnapshot).HasMaxLength(4096);
        _ = builder.Property(order => order.ApprovalActorId).HasMaxLength(128);
        _ = builder.Property(order => order.ApprovalReason).HasMaxLength(512);
        _ = builder.Property(order => order.EvidencePlacementId).HasMaxLength(64);
        _ = builder.Property(order => order.EvidenceReference).HasMaxLength(512);
        _ = builder.Property(order => order.ProofPlacementId).HasMaxLength(64);
        _ = builder.Property(order => order.DesiredAddOnCodesCsv).HasMaxLength(1024).IsRequired();
        _ = builder.Property(order => order.LicenseKeyId).HasMaxLength(32);
        ConfigureIndexes(builder);
        _ = builder.Ignore(order => order.AddOnCodes);
    }

    private static void ConfigureIdentity(EntityTypeBuilder<Order> builder)
    {
        _ = builder.Property(order => order.OfferId).HasMaxLength(64).IsRequired();
        _ = builder.Property(order => order.ProductFamilyId).HasMaxLength(64);
    }

    private static void ConfigureCheckoutTimestamps(EntityTypeBuilder<Order> builder)
    {
        _ = builder.Property(order => order.CheckoutExpiresAt);
        _ = builder.Property(order => order.CheckoutCreateForbiddenAt);
        _ = builder.Property(order => order.CheckoutCreateDeadline);
        _ = builder.Property(order => order.CheckoutLookupOnlyAt);
    }

    private static void ConfigureIndexes(EntityTypeBuilder<Order> builder)
    {
        _ = builder.HasIndex(order => new { order.TenantId, order.SubjectId, order.UpdatedOn, order.SortKey });
        _ = builder.HasIndex(order => new { order.TenantId, order.CheckoutProviderSessionId });
        _ = builder.HasIndex(order => new { order.TenantId, order.ProviderSubscriptionId });
        _ = builder.HasIndex(order => new { order.TenantId, order.ProviderInvoiceId });
        _ = builder.HasIndex(order => new { order.TenantId, order.ProviderChargeId });
        _ = builder.HasIndex(order => new { order.TenantId, order.ProviderPaymentIntentId });
        _ = builder.HasIndex(order => order.DesiredEnabled);
    }
}
