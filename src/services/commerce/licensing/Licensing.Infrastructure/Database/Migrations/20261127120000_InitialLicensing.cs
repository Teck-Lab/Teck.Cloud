using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Teck.Cloud.Commerce.Licensing.Infrastructure.Database.Migrations;

/// <inheritdoc />
public partial class _20261127120000_InitialLicensing : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.EnsureSchema(
            name: "licensing");

        migrationBuilder.CreateTable(
            name: "license_generations",
            schema: "licensing",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                tenant_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                order_id = table.Column<Guid>(type: "uuid", nullable: false),
                subscription_id = table.Column<Guid>(type: "uuid", nullable: false),
                desired_revision = table.Column<long>(type: "bigint", nullable: false),
                license_revision = table.Column<long>(type: "bigint", nullable: false),
                fence = table.Column<long>(type: "bigint", nullable: false),
                updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                is_deleted = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_license_generations", x => x.id);
            });

        migrationBuilder.CreateTable(
            name: "license_grants",
            schema: "licensing",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                tenant_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                order_id = table.Column<Guid>(type: "uuid", nullable: false),
                subscription_id = table.Column<Guid>(type: "uuid", nullable: false),
                desired_revision = table.Column<long>(type: "bigint", nullable: false),
                tier = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                canonical_add_on_codes = table.Column<string>(type: "character varying(1400)", maxLength: 1400, nullable: false),
                state = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                license_revision = table.Column<long>(type: "bigint", nullable: true),
                key_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                document = table.Column<string>(type: "text", nullable: true),
                issued_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                source_message_id = table.Column<Guid>(type: "uuid", nullable: false),
                is_deleted = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_license_grants", x => x.id);
            });

        migrationBuilder.CreateIndex(
            name: "ux_license_generations_binding",
            schema: "licensing",
            table: "license_generations",
            columns: new[] { "tenant_id", "order_id", "subscription_id" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "ix_license_grants_binding_state",
            schema: "licensing",
            table: "license_grants",
            columns: new[] { "tenant_id", "order_id", "subscription_id", "state" });

        migrationBuilder.CreateIndex(
            name: "ux_license_grants_binding_generation",
            schema: "licensing",
            table: "license_grants",
            columns: new[] { "tenant_id", "order_id", "subscription_id", "desired_revision" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "ux_license_grants_binding_license_revision",
            schema: "licensing",
            table: "license_grants",
            columns: new[] { "tenant_id", "order_id", "subscription_id", "license_revision" },
            unique: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "license_generations",
            schema: "licensing");

        migrationBuilder.DropTable(
            name: "license_grants",
            schema: "licensing");
    }
}
