using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Teck.Cloud.Commerce.Orders.Infrastructure.Database.Migrations;

/// <summary>Restores the provable no-dispatch attempt that an already-applied closure migration marked lookup-only.</summary>
[DbContext(typeof(OrdersWriteDbContext))]
[Migration("20261209030000_RestoreProvableNoDispatchCheckout")]
public sealed class RestoreProvableNoDispatchCheckout : Migration
{
    private static readonly string[] UpSqlLines =
    [
        // Entity Framework never re-runs a prior migration ID whose SQL was
        // edited after that ID was recorded, so a database that already ran the
        // broad closure keeps its marker on a provable no-dispatch attempt. The
        // repair must therefore be this later forward migration instead of an
        // exception inside either applied closure migration.
        //
        // Only the single recorded attempt that reported a create canceled
        // before dispatch, with a released order lease, no provider veto, an
        // open original cutoff, no later recovery scan progress and no durable
        // recovery window durably proves no request escaped. A recovery window
        // is fixed by TryBeginCheckoutRecovery and can be the only durable sign
        // that lookup was entered, because the cursor, session and subscription
        // evidence only appear later. A window fixed before the first attempt is
        // indistinguishable from that later entry, so the repair only clears
        // the marker when both windows are absent. Anything ambiguous (a missing
        // category), repeated, vetoed, leased, expired-cutoff, carrying recovery
        // cursor/session/subscription evidence or carrying either recovery
        // window keeps the marker and remains resolvable only by provider lookup.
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
        "  AND \"CheckoutRecoveryWindowEnd\" IS NULL;",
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

        // Re-closing a repaired order after the application may already have
        // created a provider session is unsafe: it would mark a bound or newly
        // attempted checkout lookup-only. This is the later forward repair
        // precisely because Entity Framework will not re-run an edited prior
        // migration ID, so only the provable single, released, non-vetoed
        // no-dispatch attempt with an open deadline, no subsequent recovery
        // cursor/session/subscription evidence and no recovery window of either
        // kind was cleared. Ambiguous, repeated, vetoed, leased,
        // expired-deadline, recovery-evidence and recovery-window rows keep the
        // marker.
        _ = migrationBuilder.Sql("-- The provable no-dispatch restore is not reversible: re-closing it after a provider session may exist could strand a real checkout.");
    }
}
