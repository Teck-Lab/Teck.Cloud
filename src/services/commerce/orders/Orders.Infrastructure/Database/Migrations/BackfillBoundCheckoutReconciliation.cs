using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Teck.Cloud.Commerce.Orders.Infrastructure.Database.Migrations;

/// <summary>Enqueues one checkout refresh for legacy bound sessions that lack a stored expiry.</summary>
[DbContext(typeof(OrdersWriteDbContext))]
[Migration("20261201000000_BackfillBoundCheckoutReconciliation")]
public sealed class BackfillBoundCheckoutReconciliation : Migration
{
    private static readonly string[] UpSqlLines =
    [
        "-- Legacy bound sessions predate the stored expiry. Enqueue exactly one",
        "-- checkout reconciliation per bound order that still lacks it, never",
        "-- duplicating an existing pending kind-1 job.",
        "INSERT INTO orders.\"ReconciliationJobs\" (",
        "    \"Id\", \"CreatedAt\", \"UpdatedOn\", \"IsDeleted\",",
        "    \"TenantId\", \"OrderId\", \"Kind\", \"Status\", \"DueAt\", \"Attempts\")",
        "SELECT gen_random_uuid(), now(), now(), FALSE, o.\"TenantId\", o.\"Id\", 1, 1, now(), 0",
        "FROM orders.\"Orders\" AS o",
        "WHERE o.\"IsDeleted\" = FALSE",
        "  AND o.\"CheckoutProviderSessionId\" IS NOT NULL",
        "  AND o.\"CheckoutExpiresAt\" IS NULL",
        "  AND NOT EXISTS (",
        "      SELECT 1",
        "      FROM orders.\"ReconciliationJobs\" AS j",
        "      WHERE j.\"TenantId\" = o.\"TenantId\"",
        "        AND j.\"OrderId\" = o.\"Id\"",
        "        AND j.\"Kind\" = 1",
        "        AND j.\"Status\" = 1);",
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
        _ = migrationBuilder.Sql("-- Enqueued refresh jobs are retained; they cannot be distinguished from legitimate work.");
    }
}
