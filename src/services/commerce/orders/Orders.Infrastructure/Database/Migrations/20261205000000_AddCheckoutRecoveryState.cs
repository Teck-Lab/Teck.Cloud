using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Teck.Cloud.Commerce.Orders.Infrastructure.Database.Migrations;

/// <inheritdoc />
public partial class _20261205000000_AddCheckoutRecoveryState : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "CheckoutRecoveryCursor",
            schema: "orders",
            table: "Orders",
            type: "character varying(256)",
            maxLength: 256,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "CheckoutRecoverySessionId",
            schema: "orders",
            table: "Orders",
            type: "character varying(256)",
            maxLength: 256,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "CheckoutRecoverySubscriptionId",
            schema: "orders",
            table: "Orders",
            type: "character varying(256)",
            maxLength: 256,
            nullable: true);

        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "CheckoutRecoveryWindowEnd",
            schema: "orders",
            table: "Orders",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "CheckoutRecoveryWindowStart",
            schema: "orders",
            table: "Orders",
            type: "timestamp with time zone",
            nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "CheckoutRecoveryCursor",
            schema: "orders",
            table: "Orders");

        migrationBuilder.DropColumn(
            name: "CheckoutRecoverySessionId",
            schema: "orders",
            table: "Orders");

        migrationBuilder.DropColumn(
            name: "CheckoutRecoverySubscriptionId",
            schema: "orders",
            table: "Orders");

        migrationBuilder.DropColumn(
            name: "CheckoutRecoveryWindowEnd",
            schema: "orders",
            table: "Orders");

        migrationBuilder.DropColumn(
            name: "CheckoutRecoveryWindowStart",
            schema: "orders",
            table: "Orders");
    }
}
