using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Teck.Cloud.Commerce.Orders.Infrastructure.Database.Migrations;

/// <summary>Re-closes checkout create windows for databases that applied the earlier deadline revision.</summary>
[DbContext(typeof(OrdersWriteDbContext))]
[Migration("20261209020000_CloseLegacyCheckoutCreateWindows")]
public sealed class CloseLegacyCheckoutCreateWindows : Migration
{
    private static readonly string[] UpSqlLines =
    [
        // A database that already recorded the earlier revision of the deadline
        // migration never re-runs its corrected SQL, so an unbound attempt with
        // no lookup marker can still look create-eligible. Fail closed again in
        // a forward migration instead of editing applied history. An unbound
        // attempt may have dispatched a provider create, so it becomes
        // lookup-only. The single exception is provable: one recorded attempt
        // whose error says the POST was canceled before dispatch, with a
        // cleared lease, no provider veto and an open original cutoff, durably
        // proves no request escaped and stays create-eligible. Every
        // ambiguous, repeated, vetoed or unknown-cutoff row remains lookup-only
        // permanently; only provider lookup may resolve it. A missing error
        // category is not provable either, so the category comparison is
        // coalesced instead of evaluating to SQL NULL and skipping the row
        // from this closure entirely.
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

        // An unknown cutoff stays at the earliest supported bound; it is never
        // extended to the old 24h maximum that could reopen a closed window.
        "UPDATE orders.\"Orders\"\n" +
        "SET \"CheckoutCreateDeadline\" = COALESCE(\"CheckoutRecoveryWindowStart\" + interval '1 hour', \"LastCheckoutAttemptAt\", \"CheckoutRequestedAt\") + interval '1 hour'\n" +
        "WHERE \"CheckoutCreateDeadline\" IS NULL AND \"CheckoutCreateAttempts\" > 0;",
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
        _ = migrationBuilder.Sql("-- The checkout data closure is not reversible: reopening a create window that may already have dispatched a provider checkout could duplicate it.");
    }
}
