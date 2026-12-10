using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Teck.Cloud.Commerce.Orders.Infrastructure.Database.Migrations;

/// <summary>Adds the fixed lookup-only checkout recovery window and resumable provider scan state.</summary>
[DbContext(typeof(OrdersWriteDbContext))]
[Migration("20261205000000_AddCheckoutRecoveryState")]
public sealed class AddCheckoutRecoveryState : Migration
{
    private static readonly string[] UpSqlLines =
    [
        "ALTER TABLE orders.\"Orders\" ADD COLUMN IF NOT EXISTS \"CheckoutRecoveryWindowStart\" timestamp with time zone NULL;",
        "ALTER TABLE orders.\"Orders\" ADD COLUMN IF NOT EXISTS \"CheckoutRecoveryWindowEnd\" timestamp with time zone NULL;",
        "ALTER TABLE orders.\"Orders\" ADD COLUMN IF NOT EXISTS \"CheckoutRecoveryCursor\" text NULL;",
        "ALTER TABLE orders.\"Orders\" ADD COLUMN IF NOT EXISTS \"CheckoutRecoverySessionId\" text NULL;",
        "ALTER TABLE orders.\"Orders\" ADD COLUMN IF NOT EXISTS \"CheckoutRecoverySubscriptionId\" text NULL;",
    ];

    private static readonly string[] DownSqlLines =
    [
        "ALTER TABLE orders.\"Orders\" DROP COLUMN IF EXISTS \"CheckoutRecoverySubscriptionId\";",
        "ALTER TABLE orders.\"Orders\" DROP COLUMN IF EXISTS \"CheckoutRecoverySessionId\";",
        "ALTER TABLE orders.\"Orders\" DROP COLUMN IF EXISTS \"CheckoutRecoveryCursor\";",
        "ALTER TABLE orders.\"Orders\" DROP COLUMN IF EXISTS \"CheckoutRecoveryWindowEnd\";",
        "ALTER TABLE orders.\"Orders\" DROP COLUMN IF EXISTS \"CheckoutRecoveryWindowStart\";",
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
