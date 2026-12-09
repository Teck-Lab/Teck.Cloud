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
        // a forward migration instead of editing applied history.
        "UPDATE orders.\"Orders\"\n" +
        "SET \"CheckoutLookupOnlyAt\" = COALESCE(\"CheckoutRecoveryWindowStart\" + interval '1 hour', \"LastCheckoutAttemptAt\", \"CheckoutRequestedAt\")\n" +
        "WHERE \"CheckoutLookupOnlyAt\" IS NULL AND \"CheckoutProviderSessionId\" IS NULL AND \"CheckoutCreateAttempts\" > 0;",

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
