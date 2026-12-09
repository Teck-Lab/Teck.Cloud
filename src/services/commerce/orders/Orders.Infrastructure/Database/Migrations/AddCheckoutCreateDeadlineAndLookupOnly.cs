using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Teck.Cloud.Commerce.Orders.Infrastructure.Database.Migrations;

/// <summary>Adds the fixed checkout create cutoff and the irreversible lookup-only marker.</summary>
[DbContext(typeof(OrdersWriteDbContext))]
[Migration("20261209010000_AddCheckoutCreateDeadlineAndLookupOnly")]
public sealed class AddCheckoutCreateDeadlineAndLookupOnly : Migration
{
    private static readonly string[] UpSqlLines =
    [
        "ALTER TABLE orders.\"Orders\" ADD COLUMN IF NOT EXISTS \"CheckoutCreateDeadline\" timestamp with time zone NULL;",
        "ALTER TABLE orders.\"Orders\" ADD COLUMN IF NOT EXISTS \"CheckoutLookupOnlyAt\" timestamp with time zone NULL;",

        // Conservative upgrade rule: recovery evidence (a resumable cursor, a
        // verified candidate, or a conclusive ambiguity error) means a provider
        // create may already have escaped, so the predecessor state closes the
        // create path permanently.
        "UPDATE orders.\"Orders\"\n" +
        "SET \"CheckoutLookupOnlyAt\" = COALESCE(\"CheckoutRecoveryWindowStart\" + interval '1 hour', \"LastCheckoutAttemptAt\", \"CheckoutRequestedAt\")\n" +
        "WHERE \"CheckoutLookupOnlyAt\" IS NULL AND \"CheckoutProviderSessionId\" IS NULL AND \"CheckoutCreateAttempts\" > 0\n" +
        "  AND (\"CheckoutRecoveryCursor\" IS NOT NULL OR \"CheckoutRecoverySessionId\" IS NOT NULL\n" +
        "       OR \"CheckoutRecoverySubscriptionId\" IS NOT NULL\n" +
        "       OR \"CheckoutLastErrorCategory\" IN ('checkout_recovery_incomplete','checkout_conflict','checkout_not_found'));",

        // The legacy cutoff is unknown, so use the old 24h maximum measured
        // from the first durable attempt. A shorter current setting must never
        // close a predecessor window earlier than its own contract did.
        "UPDATE orders.\"Orders\"\n" +
        "SET \"CheckoutCreateDeadline\" = COALESCE(\"CheckoutRecoveryWindowStart\" + interval '1 hour', \"LastCheckoutAttemptAt\", \"CheckoutRequestedAt\") + interval '24 hours'\n" +
        "WHERE \"CheckoutCreateDeadline\" IS NULL AND \"CheckoutCreateAttempts\" > 0;",
    ];

    private static readonly string[] DownSqlLines =
    [
        "ALTER TABLE orders.\"Orders\" DROP COLUMN IF EXISTS \"CheckoutLookupOnlyAt\";",
        "ALTER TABLE orders.\"Orders\" DROP COLUMN IF EXISTS \"CheckoutCreateDeadline\";",
    ];

    /// <inheritdoc/>
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);
        _ = migrationBuilder.Sql(string.Join('\n', UpSqlLines));
    }

    /// <inheritdoc/>
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);
        _ = migrationBuilder.Sql(string.Join('\n', DownSqlLines));
    }
}
