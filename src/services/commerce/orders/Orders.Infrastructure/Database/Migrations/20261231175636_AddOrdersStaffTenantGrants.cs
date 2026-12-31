using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable
#pragma warning disable MA0136 // Multiline raw SQL procedure bodies intentionally contain line breaks.

namespace Teck.Cloud.Commerce.Orders.Infrastructure.Database.Migrations;

/// <inheritdoc />
public partial class _20261231175636_AddOrdersStaffTenantGrants : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.EnsureSchema(
            name: "orders_authorization");

        migrationBuilder.CreateTable(
            name: "StaffGrantAudit",
            schema: "orders_authorization",
            columns: table => new
            {
                Id = table.Column<long>(type: "bigint", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                OccurredAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()"),
                Actor = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                Reason = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                Action = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                Issuer = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                Subject = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                TenantId = table.Column<string>(type: "character varying(36)", maxLength: 36, nullable: false),
                Permission = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                Changed = table.Column<bool>(type: "boolean", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_StaffGrantAudit", x => x.Id);
                table.CheckConstraint("CK_StaffGrantAudit_Action", "\"Action\" IN ('grant', 'revoke')");
                table.CheckConstraint("CK_StaffGrantAudit_Actor", "char_length(\"Actor\") BETWEEN 1 AND 128");
                table.CheckConstraint("CK_StaffGrantAudit_Reason", "char_length(\"Reason\") BETWEEN 1 AND 512");
            });

        migrationBuilder.CreateTable(
            name: "StaffGrants",
            schema: "orders_authorization",
            columns: table => new
            {
                Issuer = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                Subject = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                TenantId = table.Column<string>(type: "character varying(36)", maxLength: 36, nullable: false),
                Permission = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                GrantedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()")
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_StaffGrants", x => new { x.Issuer, x.Subject, x.TenantId, x.Permission });
                table.CheckConstraint("CK_StaffGrants_Issuer", "char_length(\"Issuer\") BETWEEN 1 AND 512");
                table.CheckConstraint("CK_StaffGrants_Permission", "\"Permission\" IN ('CommerceOrdersRead', 'CommerceOrdersDecide', 'CommercePlacementRecord')");
                table.CheckConstraint("CK_StaffGrants_Subject", "char_length(\"Subject\") BETWEEN 1 AND 128");
                table.CheckConstraint("CK_StaffGrants_TenantId", "\"TenantId\" ~ '^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$'");
            });

        migrationBuilder.CreateIndex(
            name: "IX_StaffGrantAudit_Subject",
            schema: "orders_authorization",
            table: "StaffGrantAudit",
            columns: new[] { "Issuer", "Subject", "OccurredAt" });

        migrationBuilder.CreateIndex(
            name: "IX_StaffGrants_Issuer_Subject_Permission",
            schema: "orders_authorization",
            table: "StaffGrants",
            columns: new[] { "Issuer", "Subject", "Permission" });

        migrationBuilder.Sql(
            """
            CREATE OR REPLACE FUNCTION orders_authorization.grant_staff_permission(
                p_actor text, p_reason text, p_issuer text, p_subject text, p_tenant_id text, p_permission text)
            RETURNS boolean
            LANGUAGE plpgsql
            AS $function$
            DECLARE
                organization_count integer;
                already_granted boolean;
                tenant_assigned boolean;
            BEGIN
                IF p_actor IS NULL OR btrim(p_actor) = '' OR char_length(p_actor) > 128 THEN
                    RAISE EXCEPTION 'staff grant actor is required and bounded' USING ERRCODE = '22023';
                END IF;
                IF p_reason IS NULL OR btrim(p_reason) = '' OR char_length(p_reason) > 512 THEN
                    RAISE EXCEPTION 'staff grant reason is required and bounded' USING ERRCODE = '22023';
                END IF;
                IF p_issuer IS NULL OR btrim(p_issuer) = '' OR char_length(p_issuer) > 512
                    OR p_subject IS NULL OR btrim(p_subject) = '' OR char_length(p_subject) > 128
                    OR p_tenant_id IS NULL
                    OR p_tenant_id !~ '^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$'
                    OR p_permission IS NULL
                    OR p_permission NOT IN ('CommerceOrdersRead', 'CommerceOrdersDecide', 'CommercePlacementRecord') THEN
                    RAISE EXCEPTION 'staff grant identity, tenant or permission is invalid' USING ERRCODE = '22023';
                END IF;
                PERFORM pg_advisory_xact_lock(hashtextextended(p_issuer || E'\n' || p_subject, 0));
                SELECT EXISTS (
                    SELECT 1
                    FROM orders_authorization."StaffGrants"
                    WHERE "Issuer" = p_issuer AND "Subject" = p_subject
                      AND "TenantId" = p_tenant_id AND "Permission" = p_permission
                ) INTO already_granted;
                IF already_granted THEN
                    INSERT INTO orders_authorization."StaffGrantAudit" ("Actor", "Reason", "Action", "Issuer", "Subject", "TenantId", "Permission", "Changed")
                    VALUES (btrim(p_actor), btrim(p_reason), 'grant', p_issuer, p_subject, p_tenant_id, p_permission, false);
                    RETURN false;
                END IF;
                SELECT EXISTS (
                    SELECT 1
                    FROM orders_authorization."StaffGrants"
                    WHERE "Issuer" = p_issuer AND "Subject" = p_subject AND "TenantId" = p_tenant_id
                ) INTO tenant_assigned;
                IF NOT tenant_assigned THEN
                    SELECT count(DISTINCT "TenantId")
                    INTO organization_count
                    FROM orders_authorization."StaffGrants"
                    WHERE "Issuer" = p_issuer AND "Subject" = p_subject;
                    IF organization_count >= 32 THEN
                        RAISE EXCEPTION 'staff grant organization cap of 32 exceeded' USING ERRCODE = '23514';
                    END IF;
                END IF;
                INSERT INTO orders_authorization."StaffGrants" ("Issuer", "Subject", "TenantId", "Permission")
                VALUES (p_issuer, p_subject, p_tenant_id, p_permission);
                INSERT INTO orders_authorization."StaffGrantAudit" ("Actor", "Reason", "Action", "Issuer", "Subject", "TenantId", "Permission", "Changed")
                VALUES (btrim(p_actor), btrim(p_reason), 'grant', p_issuer, p_subject, p_tenant_id, p_permission, true);
                RETURN true;
            END
            $function$;

            CREATE OR REPLACE FUNCTION orders_authorization.revoke_staff_permission(
                p_actor text, p_reason text, p_issuer text, p_subject text, p_tenant_id text, p_permission text)
            RETURNS boolean
            LANGUAGE plpgsql
            AS $function$
            DECLARE
                removed_count integer;
            BEGIN
                IF p_actor IS NULL OR btrim(p_actor) = '' OR char_length(p_actor) > 128 THEN
                    RAISE EXCEPTION 'staff grant actor is required and bounded' USING ERRCODE = '22023';
                END IF;
                IF p_reason IS NULL OR btrim(p_reason) = '' OR char_length(p_reason) > 512 THEN
                    RAISE EXCEPTION 'staff grant reason is required and bounded' USING ERRCODE = '22023';
                END IF;
                IF p_issuer IS NULL OR btrim(p_issuer) = '' OR char_length(p_issuer) > 512
                    OR p_subject IS NULL OR btrim(p_subject) = '' OR char_length(p_subject) > 128
                    OR p_tenant_id IS NULL
                    OR p_tenant_id !~ '^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$'
                    OR p_permission IS NULL
                    OR p_permission NOT IN ('CommerceOrdersRead', 'CommerceOrdersDecide', 'CommercePlacementRecord') THEN
                    RAISE EXCEPTION 'staff grant identity, tenant or permission is invalid' USING ERRCODE = '22023';
                END IF;
                PERFORM pg_advisory_xact_lock(hashtextextended(p_issuer || E'\n' || p_subject, 0));
                DELETE FROM orders_authorization."StaffGrants"
                WHERE "Issuer" = p_issuer AND "Subject" = p_subject
                  AND "TenantId" = p_tenant_id AND "Permission" = p_permission;
                GET DIAGNOSTICS removed_count = ROW_COUNT;
                INSERT INTO orders_authorization."StaffGrantAudit" ("Actor", "Reason", "Action", "Issuer", "Subject", "TenantId", "Permission", "Changed")
                VALUES (btrim(p_actor), btrim(p_reason), 'revoke', p_issuer, p_subject, p_tenant_id, p_permission, removed_count > 0);
                RETURN removed_count > 0;
            END
            $function$;

            CREATE OR REPLACE FUNCTION orders_authorization.revoke_staff_subject(
                p_actor text, p_reason text, p_issuer text, p_subject text)
            RETURNS integer
            LANGUAGE plpgsql
            AS $function$
            DECLARE
                removed_count integer;
            BEGIN
                IF p_actor IS NULL OR btrim(p_actor) = '' OR char_length(p_actor) > 128 THEN
                    RAISE EXCEPTION 'staff grant actor is required and bounded' USING ERRCODE = '22023';
                END IF;
                IF p_reason IS NULL OR btrim(p_reason) = '' OR char_length(p_reason) > 512 THEN
                    RAISE EXCEPTION 'staff grant reason is required and bounded' USING ERRCODE = '22023';
                END IF;
                IF p_issuer IS NULL OR btrim(p_issuer) = '' OR char_length(p_issuer) > 512
                    OR p_subject IS NULL OR btrim(p_subject) = '' OR char_length(p_subject) > 128 THEN
                    RAISE EXCEPTION 'staff grant identity is invalid' USING ERRCODE = '22023';
                END IF;
                PERFORM pg_advisory_xact_lock(hashtextextended(p_issuer || E'\n' || p_subject, 0));
                WITH removed AS (
                    DELETE FROM orders_authorization."StaffGrants"
                    WHERE "Issuer" = p_issuer AND "Subject" = p_subject
                    RETURNING "Issuer", "Subject", "TenantId", "Permission"
                )
                INSERT INTO orders_authorization."StaffGrantAudit" ("Actor", "Reason", "Action", "Issuer", "Subject", "TenantId", "Permission", "Changed")
                SELECT btrim(p_actor), btrim(p_reason), 'revoke', "Issuer", "Subject", "TenantId", "Permission", true
                FROM removed;
                GET DIAGNOSTICS removed_count = ROW_COUNT;
                RETURN removed_count;
            END
            $function$;

            REVOKE ALL ON SCHEMA orders_authorization FROM PUBLIC;
            REVOKE ALL ON TABLE orders_authorization."StaffGrants", orders_authorization."StaffGrantAudit" FROM PUBLIC;
            REVOKE ALL ON FUNCTION orders_authorization.grant_staff_permission(text, text, text, text, text, text) FROM PUBLIC;
            REVOKE ALL ON FUNCTION orders_authorization.revoke_staff_permission(text, text, text, text, text, text) FROM PUBLIC;
            REVOKE ALL ON FUNCTION orders_authorization.revoke_staff_subject(text, text, text, text) FROM PUBLIC;
            GRANT USAGE ON SCHEMA orders_authorization TO orders_user;
            GRANT SELECT ON TABLE orders_authorization."StaffGrants" TO orders_user;
            """);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql(
            """
            DROP FUNCTION IF EXISTS orders_authorization.revoke_staff_subject(text, text, text, text);
            DROP FUNCTION IF EXISTS orders_authorization.revoke_staff_permission(text, text, text, text, text, text);
            DROP FUNCTION IF EXISTS orders_authorization.grant_staff_permission(text, text, text, text, text, text);
            """);

        migrationBuilder.DropTable(
            name: "StaffGrantAudit",
            schema: "orders_authorization");

        migrationBuilder.DropTable(
            name: "StaffGrants",
            schema: "orders_authorization");

        migrationBuilder.DropSchema(
            name: "orders_authorization");
    }
}
#pragma warning restore MA0136
