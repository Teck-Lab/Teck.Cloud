using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Teck.Cloud.Commerce.Orders.Infrastructure.Database.Migrations;

/// <inheritdoc />
public partial class _20261209030000_RestoreProvableNoDispatchCheckout : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql(
            "UPDATE orders.\"Orders\"\n" +
            "SET \"CheckoutLookupOnlyAt\" = NULL\n" +
            "WHERE \"CheckoutLookupOnlyAt\" IS NOT NULL\n" +
            "  AND \"CheckoutProviderSessionId\" IS NULL\n" +
            "  AND \"CheckoutCreateAttempts\" = 1\n" +
            "  AND \"CheckoutCreateForbiddenAt\" IS NULL\n" +
            "  AND \"CheckoutLeaseToken\" IS NULL\n" +
            "  AND COALESCE(\"CheckoutLastErrorCategory\" = 'create_not_dispatched', FALSE)\n" +
            "  AND \"CheckoutCreateDeadline\" IS NOT NULL\n" +
            "  AND \"CheckoutCreateDeadline\" > now()\n" +
            "  AND \"CheckoutRecoveryCursor\" IS NULL\n" +
            "  AND \"CheckoutRecoverySessionId\" IS NULL\n" +
            "  AND \"CheckoutRecoverySubscriptionId\" IS NULL\n" +
            "  AND \"CheckoutRecoveryWindowStart\" IS NULL\n" +
            "  AND \"CheckoutRecoveryWindowEnd\" IS NULL;");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // Reversing this repair could reopen a checkout or discard pending work.
    }
}
