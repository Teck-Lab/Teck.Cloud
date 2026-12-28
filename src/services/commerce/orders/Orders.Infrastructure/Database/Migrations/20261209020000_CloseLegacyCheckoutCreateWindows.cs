using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Teck.Cloud.Commerce.Orders.Infrastructure.Database.Migrations;

/// <inheritdoc />
public partial class _20261209020000_CloseLegacyCheckoutCreateWindows : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql(
            "UPDATE orders.\"Orders\"\n" +
            "SET \"CheckoutLookupOnlyAt\" = COALESCE(\"CheckoutRecoveryWindowStart\" + interval '1 hour', \"LastCheckoutAttemptAt\", \"CheckoutRequestedAt\")\n" +
            "WHERE \"CheckoutLookupOnlyAt\" IS NULL AND \"CheckoutProviderSessionId\" IS NULL AND \"CheckoutCreateAttempts\" > 0;\n" +
            "UPDATE orders.\"Orders\"\n" +
            "SET \"CheckoutCreateDeadline\" = COALESCE(\"CheckoutRecoveryWindowStart\" + interval '1 hour', \"LastCheckoutAttemptAt\", \"CheckoutRequestedAt\") + interval '1 hour'\n" +
            "WHERE \"CheckoutCreateDeadline\" IS NULL AND \"CheckoutCreateAttempts\" > 0;");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // Reversing this repair could reopen a checkout or discard pending work.
    }
}
