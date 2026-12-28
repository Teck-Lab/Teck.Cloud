using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable
#pragma warning disable MA0136 // Multiline raw SQL procedure bodies intentionally contain line breaks.

namespace Teck.Cloud.Commerce.Orders.Infrastructure.Database.Migrations;

/// <summary>Adds the primary staff grant relation and the audited operator grant/revoke procedures.</summary>
[DbContext(typeof(OrdersWriteDbContext))]
[Migration("20261228010000_AddStaffGrants")]
public sealed class AddStaffGrants : Migration
{
    private const string GrantProcedure = """
        CREATE OR REPLACE FUNCTION orders.grant_staff_permission(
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
                FROM orders."StaffGrants"
                WHERE "Issuer" = p_issuer AND "Subject" = p_subject
                  AND "TenantId" = p_tenant_id AND "Permission" = p_permission
            ) INTO already_granted;
            IF already_granted THEN
                INSERT INTO orders."StaffGrantAudit" ("Actor", "Reason", "Action", "Issuer", "Subject", "TenantId", "Permission", "Changed")
                VALUES (btrim(p_actor), btrim(p_reason), 'grant', p_issuer, p_subject, p_tenant_id, p_permission, false);
                RETURN false;
            END IF;
            SELECT EXISTS (
                SELECT 1
                FROM orders."StaffGrants"
                WHERE "Issuer" = p_issuer AND "Subject" = p_subject AND "TenantId" = p_tenant_id
            ) INTO tenant_assigned;
            IF NOT tenant_assigned THEN
                SELECT count(DISTINCT "TenantId")
                INTO organization_count
                FROM orders."StaffGrants"
                WHERE "Issuer" = p_issuer AND "Subject" = p_subject;
                IF organization_count >= 32 THEN
                    RAISE EXCEPTION 'staff grant organization cap of 32 exceeded' USING ERRCODE = '23514';
                END IF;
            END IF;
            INSERT INTO orders."StaffGrants" ("Issuer", "Subject", "TenantId", "Permission")
            VALUES (p_issuer, p_subject, p_tenant_id, p_permission);
            INSERT INTO orders."StaffGrantAudit" ("Actor", "Reason", "Action", "Issuer", "Subject", "TenantId", "Permission", "Changed")
            VALUES (btrim(p_actor), btrim(p_reason), 'grant', p_issuer, p_subject, p_tenant_id, p_permission, true);
            RETURN true;
        END
        $function$;
        """;

    private const string RevokeProcedure = """
        CREATE OR REPLACE FUNCTION orders.revoke_staff_permission(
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
            DELETE FROM orders."StaffGrants"
            WHERE "Issuer" = p_issuer AND "Subject" = p_subject
              AND "TenantId" = p_tenant_id AND "Permission" = p_permission;
            GET DIAGNOSTICS removed_count = ROW_COUNT;
            INSERT INTO orders."StaffGrantAudit" ("Actor", "Reason", "Action", "Issuer", "Subject", "TenantId", "Permission", "Changed")
            VALUES (btrim(p_actor), btrim(p_reason), 'revoke', p_issuer, p_subject, p_tenant_id, p_permission, removed_count > 0);
            RETURN removed_count > 0;
        END
        $function$;
        """;

    private const string RevokeSubjectProcedure = """
        CREATE OR REPLACE FUNCTION orders.revoke_staff_subject(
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
                DELETE FROM orders."StaffGrants"
                WHERE "Issuer" = p_issuer AND "Subject" = p_subject
                RETURNING "Issuer", "Subject", "TenantId", "Permission"
            )
            INSERT INTO orders."StaffGrantAudit" ("Actor", "Reason", "Action", "Issuer", "Subject", "TenantId", "Permission", "Changed")
            SELECT btrim(p_actor), btrim(p_reason), 'revoke', "Issuer", "Subject", "TenantId", "Permission", true
            FROM removed;
            GET DIAGNOSTICS removed_count = ROW_COUNT;
            RETURN removed_count;
        END
        $function$;
        """;

    private static readonly string[] UpSqlLines =
    [
        """
        CREATE TABLE IF NOT EXISTS orders."StaffGrants" (
            "Issuer" text NOT NULL,
            "Subject" text NOT NULL,
            "TenantId" text NOT NULL,
            "Permission" text NOT NULL,
            "GrantedAt" timestamp with time zone NOT NULL DEFAULT now(),
            CONSTRAINT "PK_StaffGrants" PRIMARY KEY ("Issuer", "Subject", "TenantId", "Permission"),
            CONSTRAINT "CK_StaffGrants_Issuer" CHECK (char_length("Issuer") BETWEEN 1 AND 512),
            CONSTRAINT "CK_StaffGrants_Subject" CHECK (char_length("Subject") BETWEEN 1 AND 128),
            CONSTRAINT "CK_StaffGrants_TenantId" CHECK ("TenantId" ~ '^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$'),
            CONSTRAINT "CK_StaffGrants_Permission" CHECK ("Permission" IN ('CommerceOrdersRead', 'CommerceOrdersDecide', 'CommercePlacementRecord'))
        );
        CREATE INDEX IF NOT EXISTS "IX_StaffGrants_Issuer_Subject_Permission"
            ON orders."StaffGrants" ("Issuer", "Subject", "Permission");
        CREATE TABLE IF NOT EXISTS orders."StaffGrantAudit" (
            "Id" bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
            "OccurredAt" timestamp with time zone NOT NULL DEFAULT now(),
            "Actor" text NOT NULL,
            "Reason" text NOT NULL,
            "Action" text NOT NULL,
            "Issuer" text NOT NULL,
            "Subject" text NOT NULL,
            "TenantId" text NOT NULL,
            "Permission" text NOT NULL,
            "Changed" boolean NOT NULL,
            CONSTRAINT "CK_StaffGrantAudit_Action" CHECK ("Action" IN ('grant', 'revoke')),
            CONSTRAINT "CK_StaffGrantAudit_Actor" CHECK (char_length("Actor") BETWEEN 1 AND 128),
            CONSTRAINT "CK_StaffGrantAudit_Reason" CHECK (char_length("Reason") BETWEEN 1 AND 512)
        );
        CREATE INDEX IF NOT EXISTS "IX_StaffGrantAudit_Subject"
            ON orders."StaffGrantAudit" ("Issuer", "Subject", "OccurredAt");
        REVOKE INSERT, UPDATE, DELETE, TRUNCATE ON orders."StaffGrants", orders."StaffGrantAudit" FROM PUBLIC;
        """,
        GrantProcedure,
        RevokeProcedure,
        RevokeSubjectProcedure,
        "REVOKE ALL ON FUNCTION orders.grant_staff_permission(text, text, text, text, text, text) FROM PUBLIC;",
        "REVOKE ALL ON FUNCTION orders.revoke_staff_permission(text, text, text, text, text, text) FROM PUBLIC;",
        "REVOKE ALL ON FUNCTION orders.revoke_staff_subject(text, text, text, text) FROM PUBLIC;",
    ];

    private static readonly string[] DownSqlLines =
    [
        "DROP FUNCTION IF EXISTS orders.revoke_staff_subject(text, text, text, text);",
        "DROP FUNCTION IF EXISTS orders.revoke_staff_permission(text, text, text, text, text, text);",
        "DROP FUNCTION IF EXISTS orders.grant_staff_permission(text, text, text, text, text, text);",
        "DROP TABLE IF EXISTS orders.\"StaffGrantAudit\";",
        "DROP TABLE IF EXISTS orders.\"StaffGrants\";",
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
