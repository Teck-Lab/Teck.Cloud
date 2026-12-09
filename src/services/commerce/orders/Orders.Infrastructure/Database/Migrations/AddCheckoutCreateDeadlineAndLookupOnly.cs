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
