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

        // Fail closed: an unbound attempt may have dispatched a provider
        // create, so it becomes lookup-only. The single exception is provable:
        // one recorded attempt whose error says the POST was canceled before
        // dispatch, with a cleared lease, no provider veto and an open original
        // cutoff, durably proves no request escaped and stays create-eligible.
        // Every ambiguous, repeated, vetoed or unknown-cutoff row remains
        // lookup-only permanently; only provider lookup may resolve it.
        // A missing error category is not provable either, so the category
        // comparison is coalesced instead of evaluating to SQL NULL and
        // skipping the row from this closure entirely.
        "UPDATE orders.\"Orders\"\n" +
        "SET \"CheckoutLookupOnlyAt\" = COALESCE(\"CheckoutRecoveryWindowStart\" + interval '1 hour', \"LastCheckoutAttemptAt\", \"CheckoutRequestedAt\")\n" +
        "WHERE \"CheckoutLookupOnlyAt\" IS NULL\n" +
        "  AND \"CheckoutProviderSessionId\" IS NULL\n" +
        "  AND \"CheckoutCreateAttempts\" > 0\n" +
        "  AND NOT (\n" +
        "      \"CheckoutCreateAttempts\" = 1\n" +
        "      AND \"CheckoutCreateForbiddenAt\" IS NULL\n" +
        "      AND \"CheckoutLeaseToken\" IS NULL\n" +
        "      AND COALESCE(\"CheckoutLastErrorCategory\" = 'create_not_dispatched', FALSE)\n" +
        "      AND \"CheckoutCreateDeadline\" IS NOT NULL\n" +
        "      AND \"CheckoutCreateDeadline\" > now()\n" +
        "  );",

        // An unknown historical cutoff means replay eligibility cannot be
        // established, so the create path stays closed. The earliest supported
        // bound is recorded as the cutoff; it is never extended to the old 24h
        // maximum, which could reopen a predecessor's already-closed window.
        "UPDATE orders.\"Orders\"\n" +
        "SET \"CheckoutCreateDeadline\" = COALESCE(\"CheckoutRecoveryWindowStart\" + interval '1 hour', \"LastCheckoutAttemptAt\", \"CheckoutRequestedAt\") + interval '1 hour'\n" +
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
