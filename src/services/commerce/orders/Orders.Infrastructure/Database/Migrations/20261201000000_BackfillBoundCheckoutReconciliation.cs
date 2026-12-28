using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Teck.Cloud.Commerce.Orders.Infrastructure.Database.Migrations;

/// <inheritdoc />
public partial class _20261201000000_BackfillBoundCheckoutReconciliation : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql(
            "-- Legacy bound sessions predate the stored expiry. Enqueue exactly one\n" +
            "-- checkout reconciliation per bound order that still lacks it, never\n" +
            "-- duplicating an existing pending kind-1 job.\n" +
            "INSERT INTO orders.\"ReconciliationJobs\" (\n" +
            "    \"Id\", \"CreatedAt\", \"UpdatedOn\", \"IsDeleted\",\n" +
            "    \"TenantId\", \"OrderId\", \"Kind\", \"Status\", \"DueAt\", \"Attempts\")\n" +
            "SELECT gen_random_uuid(), now(), now(), FALSE, o.\"TenantId\", o.\"Id\", 1, 1, now(), 0\n" +
            "FROM orders.\"Orders\" AS o\n" +
            "WHERE o.\"IsDeleted\" = FALSE\n" +
            "  AND o.\"CheckoutProviderSessionId\" IS NOT NULL\n" +
            "  AND o.\"CheckoutExpiresAt\" IS NULL\n" +
            "  AND NOT EXISTS (\n" +
            "      SELECT 1\n" +
            "      FROM orders.\"ReconciliationJobs\" AS j\n" +
            "      WHERE j.\"TenantId\" = o.\"TenantId\"\n" +
            "        AND j.\"OrderId\" = o.\"Id\"\n" +
            "        AND j.\"Kind\" = 1\n" +
            "        AND j.\"Status\" = 1);");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // Reversing this repair could reopen a checkout or discard pending work.
    }
}
