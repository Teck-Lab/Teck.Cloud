using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Teck.Cloud.Commerce.Orders.Infrastructure.Database.Migrations;

/// <inheritdoc />
public partial class _20261228141207_AlignOrdersWriteModel : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.RenameIndex(
            name: "IX_ReconciliationJobs_Tenant_Order_Kind_Pending",
            schema: "orders",
            table: "ReconciliationJobs",
            newName: "IX_ReconciliationJobs_TenantId_OrderId_Kind");

        migrationBuilder.RenameIndex(
            name: "IX_ReconciliationJobs_Status_Due",
            schema: "orders",
            table: "ReconciliationJobs",
            newName: "IX_ReconciliationJobs_Status_DueAt");

        migrationBuilder.RenameIndex(
            name: "IX_ProviderEventReceipts_Account_Event",
            schema: "orders",
            table: "ProviderEventReceipts",
            newName: "IX_ProviderEventReceipts_AccountId_EventId");

        migrationBuilder.RenameIndex(
            name: "IX_PlacementProbeWork_Terminal_Due",
            schema: "orders",
            table: "PlacementProbeWork",
            newName: "IX_PlacementProbeWork_Terminal_DueAt");

        migrationBuilder.RenameIndex(
            name: "IX_PlacementProbeWork_Tenant_Order",
            schema: "orders",
            table: "PlacementProbeWork",
            newName: "IX_PlacementProbeWork_TenantId_OrderId");

        migrationBuilder.RenameIndex(
            name: "IX_Orders_Tenant_Subscription",
            schema: "orders",
            table: "Orders",
            newName: "IX_Orders_TenantId_ProviderSubscriptionId");

        migrationBuilder.RenameIndex(
            name: "IX_Orders_Tenant_Subject_Updated_Sort",
            schema: "orders",
            table: "Orders",
            newName: "IX_Orders_TenantId_SubjectId_UpdatedOn_SortKey");

        migrationBuilder.RenameIndex(
            name: "IX_Orders_Tenant_Session",
            schema: "orders",
            table: "Orders",
            newName: "IX_Orders_TenantId_CheckoutProviderSessionId");

        migrationBuilder.RenameIndex(
            name: "IX_Orders_Tenant_PaymentIntent",
            schema: "orders",
            table: "Orders",
            newName: "IX_Orders_TenantId_ProviderPaymentIntentId");

        migrationBuilder.RenameIndex(
            name: "IX_Orders_Tenant_Invoice",
            schema: "orders",
            table: "Orders",
            newName: "IX_Orders_TenantId_ProviderInvoiceId");

        migrationBuilder.RenameIndex(
            name: "IX_Orders_Tenant_Charge",
            schema: "orders",
            table: "Orders",
            newName: "IX_Orders_TenantId_ProviderChargeId");

        migrationBuilder.RenameIndex(
            name: "IX_OrderAudit_Tenant_Order_Occurred",
            schema: "orders",
            table: "OrderAudit",
            newName: "IX_OrderAudit_TenantId_OrderId_OccurredAt");

        migrationBuilder.RenameIndex(
            name: "IX_IdempotencyReceipts_Tenant_Subject_Key",
            schema: "orders",
            table: "IdempotencyReceipts",
            newName: "IX_IdempotencyReceipts_TenantId_SubjectId_IdempotencyKey");

        migrationBuilder.AlterColumn<string>(
            name: "TenantId",
            schema: "orders",
            table: "ReconciliationJobs",
            type: "character varying(64)",
            maxLength: 64,
            nullable: false,
            oldClrType: typeof(string),
            oldType: "text");

        migrationBuilder.AlterColumn<string>(
            name: "LastErrorCategory",
            schema: "orders",
            table: "ReconciliationJobs",
            type: "character varying(64)",
            maxLength: 64,
            nullable: true,
            oldClrType: typeof(string),
            oldType: "text",
            oldNullable: true);

        migrationBuilder.AlterColumn<string>(
            name: "TenantId",
            schema: "orders",
            table: "ProviderEventReceipts",
            type: "character varying(64)",
            maxLength: 64,
            nullable: true,
            oldClrType: typeof(string),
            oldType: "text",
            oldNullable: true);

        migrationBuilder.AlterColumn<string>(
            name: "PayloadHash",
            schema: "orders",
            table: "ProviderEventReceipts",
            type: "character varying(64)",
            maxLength: 64,
            nullable: false,
            oldClrType: typeof(string),
            oldType: "text");

        migrationBuilder.AlterColumn<string>(
            name: "LastErrorCategory",
            schema: "orders",
            table: "ProviderEventReceipts",
            type: "character varying(64)",
            maxLength: 64,
            nullable: true,
            oldClrType: typeof(string),
            oldType: "text",
            oldNullable: true);

        migrationBuilder.AlterColumn<string>(
            name: "EventType",
            schema: "orders",
            table: "ProviderEventReceipts",
            type: "character varying(128)",
            maxLength: 128,
            nullable: false,
            oldClrType: typeof(string),
            oldType: "text");

        migrationBuilder.AlterColumn<string>(
            name: "EventId",
            schema: "orders",
            table: "ProviderEventReceipts",
            type: "character varying(256)",
            maxLength: 256,
            nullable: false,
            oldClrType: typeof(string),
            oldType: "text");

        migrationBuilder.AlterColumn<string>(
            name: "AccountId",
            schema: "orders",
            table: "ProviderEventReceipts",
            type: "character varying(128)",
            maxLength: 128,
            nullable: false,
            oldClrType: typeof(string),
            oldType: "text");

        migrationBuilder.AlterColumn<string>(
            name: "TenantId",
            schema: "orders",
            table: "PlacementProbeWork",
            type: "character varying(64)",
            maxLength: 64,
            nullable: false,
            oldClrType: typeof(string),
            oldType: "text");

        migrationBuilder.AlterColumn<string>(
            name: "PlacementId",
            schema: "orders",
            table: "PlacementProbeWork",
            type: "character varying(64)",
            maxLength: 64,
            nullable: false,
            oldClrType: typeof(string),
            oldType: "text");

        migrationBuilder.AlterColumn<string>(
            name: "VerifiedPriceSnapshot",
            schema: "orders",
            table: "Orders",
            type: "character varying(4096)",
            maxLength: 4096,
            nullable: true,
            oldClrType: typeof(string),
            oldType: "text",
            oldNullable: true);

        migrationBuilder.AlterColumn<string>(
            name: "VerifiedPriceKey",
            schema: "orders",
            table: "Orders",
            type: "character varying(2048)",
            maxLength: 2048,
            nullable: true,
            oldClrType: typeof(string),
            oldType: "text",
            oldNullable: true);

        migrationBuilder.AlterColumn<string>(
            name: "TenantId",
            schema: "orders",
            table: "Orders",
            type: "character varying(64)",
            maxLength: 64,
            nullable: false,
            oldClrType: typeof(string),
            oldType: "text");

        migrationBuilder.AlterColumn<string>(
            name: "SubjectId",
            schema: "orders",
            table: "Orders",
            type: "character varying(128)",
            maxLength: 128,
            nullable: false,
            oldClrType: typeof(string),
            oldType: "text");

        migrationBuilder.AlterColumn<string>(
            name: "SortKey",
            schema: "orders",
            table: "Orders",
            type: "character varying(36)",
            maxLength: 36,
            nullable: false,
            oldClrType: typeof(string),
            oldType: "text");

        migrationBuilder.AlterColumn<string>(
            name: "ProviderSubscriptionId",
            schema: "orders",
            table: "Orders",
            type: "character varying(256)",
            maxLength: 256,
            nullable: true,
            oldClrType: typeof(string),
            oldType: "text",
            oldNullable: true);

        migrationBuilder.AlterColumn<string>(
            name: "ProviderPaymentIntentId",
            schema: "orders",
            table: "Orders",
            type: "character varying(256)",
            maxLength: 256,
            nullable: true,
            oldClrType: typeof(string),
            oldType: "text",
            oldNullable: true);

        migrationBuilder.AlterColumn<string>(
            name: "ProviderMode",
            schema: "orders",
            table: "Orders",
            type: "character varying(16)",
            maxLength: 16,
            nullable: true,
            oldClrType: typeof(string),
            oldType: "text",
            oldNullable: true);

        migrationBuilder.AlterColumn<string>(
            name: "ProviderInvoiceId",
            schema: "orders",
            table: "Orders",
            type: "character varying(256)",
            maxLength: 256,
            nullable: true,
            oldClrType: typeof(string),
            oldType: "text",
            oldNullable: true);

        migrationBuilder.AlterColumn<string>(
            name: "ProviderIdempotencyKey",
            schema: "orders",
            table: "Orders",
            type: "character varying(128)",
            maxLength: 128,
            nullable: false,
            oldClrType: typeof(string),
            oldType: "text");

        migrationBuilder.AlterColumn<string>(
            name: "ProviderChargeId",
            schema: "orders",
            table: "Orders",
            type: "character varying(256)",
            maxLength: 256,
            nullable: true,
            oldClrType: typeof(string),
            oldType: "text",
            oldNullable: true);

        migrationBuilder.AlterColumn<string>(
            name: "ProviderAccountId",
            schema: "orders",
            table: "Orders",
            type: "character varying(128)",
            maxLength: 128,
            nullable: true,
            oldClrType: typeof(string),
            oldType: "text",
            oldNullable: true);

        migrationBuilder.AlterColumn<string>(
            name: "ProofPlacementId",
            schema: "orders",
            table: "Orders",
            type: "character varying(64)",
            maxLength: 64,
            nullable: true,
            oldClrType: typeof(string),
            oldType: "text",
            oldNullable: true);

        migrationBuilder.AlterColumn<string>(
            name: "OfferId",
            schema: "orders",
            table: "Orders",
            type: "character varying(64)",
            maxLength: 64,
            nullable: false,
            oldClrType: typeof(string),
            oldType: "text");

        migrationBuilder.AlterColumn<string>(
            name: "LicenseKeyId",
            schema: "orders",
            table: "Orders",
            type: "character varying(32)",
            maxLength: 32,
            nullable: true,
            oldClrType: typeof(string),
            oldType: "text",
            oldNullable: true);

        migrationBuilder.AlterColumn<string>(
            name: "EvidenceReference",
            schema: "orders",
            table: "Orders",
            type: "character varying(512)",
            maxLength: 512,
            nullable: true,
            oldClrType: typeof(string),
            oldType: "text",
            oldNullable: true);

        migrationBuilder.AlterColumn<string>(
            name: "EvidencePlacementId",
            schema: "orders",
            table: "Orders",
            type: "character varying(64)",
            maxLength: 64,
            nullable: true,
            oldClrType: typeof(string),
            oldType: "text",
            oldNullable: true);

        migrationBuilder.AlterColumn<string>(
            name: "DesiredAddOnCodesCsv",
            schema: "orders",
            table: "Orders",
            type: "character varying(1024)",
            maxLength: 1024,
            nullable: false,
            oldClrType: typeof(string),
            oldType: "text");

        migrationBuilder.AlterColumn<string>(
            name: "Currency",
            schema: "orders",
            table: "Orders",
            type: "character varying(3)",
            maxLength: 3,
            nullable: false,
            oldClrType: typeof(string),
            oldType: "text");

        migrationBuilder.AlterColumn<string>(
            name: "CheckoutUrl",
            schema: "orders",
            table: "Orders",
            type: "character varying(2048)",
            maxLength: 2048,
            nullable: true,
            oldClrType: typeof(string),
            oldType: "text",
            oldNullable: true);

        migrationBuilder.AlterColumn<string>(
            name: "CheckoutRecoverySubscriptionId",
            schema: "orders",
            table: "Orders",
            type: "character varying(256)",
            maxLength: 256,
            nullable: true,
            oldClrType: typeof(string),
            oldType: "text",
            oldNullable: true);

        migrationBuilder.AlterColumn<string>(
            name: "CheckoutRecoverySessionId",
            schema: "orders",
            table: "Orders",
            type: "character varying(256)",
            maxLength: 256,
            nullable: true,
            oldClrType: typeof(string),
            oldType: "text",
            oldNullable: true);

        migrationBuilder.AlterColumn<string>(
            name: "CheckoutRecoveryCursor",
            schema: "orders",
            table: "Orders",
            type: "character varying(256)",
            maxLength: 256,
            nullable: true,
            oldClrType: typeof(string),
            oldType: "text",
            oldNullable: true);

        migrationBuilder.AlterColumn<string>(
            name: "CheckoutProviderSessionId",
            schema: "orders",
            table: "Orders",
            type: "character varying(256)",
            maxLength: 256,
            nullable: true,
            oldClrType: typeof(string),
            oldType: "text",
            oldNullable: true);

        migrationBuilder.AlterColumn<string>(
            name: "CheckoutProviderMode",
            schema: "orders",
            table: "Orders",
            type: "character varying(16)",
            maxLength: 16,
            nullable: true,
            oldClrType: typeof(string),
            oldType: "text",
            oldNullable: true);

        migrationBuilder.AlterColumn<string>(
            name: "CheckoutLastErrorCategory",
            schema: "orders",
            table: "Orders",
            type: "character varying(64)",
            maxLength: 64,
            nullable: true,
            oldClrType: typeof(string),
            oldType: "text",
            oldNullable: true);

        migrationBuilder.AlterColumn<string>(
            name: "CatalogPriceSnapshot",
            schema: "orders",
            table: "Orders",
            type: "character varying(4096)",
            maxLength: 4096,
            nullable: false,
            oldClrType: typeof(string),
            oldType: "text");

        migrationBuilder.AlterColumn<string>(
            name: "ApprovalReason",
            schema: "orders",
            table: "Orders",
            type: "character varying(512)",
            maxLength: 512,
            nullable: true,
            oldClrType: typeof(string),
            oldType: "text",
            oldNullable: true);

        migrationBuilder.AlterColumn<string>(
            name: "ApprovalActorId",
            schema: "orders",
            table: "Orders",
            type: "character varying(128)",
            maxLength: 128,
            nullable: true,
            oldClrType: typeof(string),
            oldType: "text",
            oldNullable: true);

        migrationBuilder.AlterColumn<string>(
            name: "AddOnCodesCsv",
            schema: "orders",
            table: "Orders",
            type: "character varying(1024)",
            maxLength: 1024,
            nullable: false,
            oldClrType: typeof(string),
            oldType: "text");

        migrationBuilder.AlterColumn<string>(
            name: "TenantId",
            schema: "orders",
            table: "OrderAudit",
            type: "character varying(64)",
            maxLength: 64,
            nullable: false,
            oldClrType: typeof(string),
            oldType: "text");

        migrationBuilder.AlterColumn<string>(
            name: "Reason",
            schema: "orders",
            table: "OrderAudit",
            type: "character varying(512)",
            maxLength: 512,
            nullable: true,
            oldClrType: typeof(string),
            oldType: "text",
            oldNullable: true);

        migrationBuilder.AlterColumn<string>(
            name: "ActorId",
            schema: "orders",
            table: "OrderAudit",
            type: "character varying(128)",
            maxLength: 128,
            nullable: false,
            oldClrType: typeof(string),
            oldType: "text");

        migrationBuilder.AlterColumn<string>(
            name: "TenantId",
            schema: "orders",
            table: "IdempotencyReceipts",
            type: "character varying(64)",
            maxLength: 64,
            nullable: false,
            oldClrType: typeof(string),
            oldType: "text");

        migrationBuilder.AlterColumn<string>(
            name: "SubjectId",
            schema: "orders",
            table: "IdempotencyReceipts",
            type: "character varying(128)",
            maxLength: 128,
            nullable: false,
            oldClrType: typeof(string),
            oldType: "text");

        migrationBuilder.AlterColumn<string>(
            name: "IdempotencyKey",
            schema: "orders",
            table: "IdempotencyReceipts",
            type: "character varying(36)",
            maxLength: 36,
            nullable: false,
            oldClrType: typeof(string),
            oldType: "text");

        migrationBuilder.AlterColumn<string>(
            name: "TotalCurrency",
            schema: "orders",
            table: "Baskets",
            type: "character varying(3)",
            maxLength: 3,
            nullable: true,
            oldClrType: typeof(string),
            oldType: "text",
            oldNullable: true);

        migrationBuilder.AlterColumn<string>(
            name: "TenantId",
            schema: "orders",
            table: "Baskets",
            type: "character varying(64)",
            maxLength: 64,
            nullable: false,
            oldClrType: typeof(string),
            oldType: "text");

        migrationBuilder.AlterColumn<string>(
            name: "SubjectId",
            schema: "orders",
            table: "Baskets",
            type: "character varying(128)",
            maxLength: 128,
            nullable: false,
            oldClrType: typeof(string),
            oldType: "text");

        migrationBuilder.AlterColumn<string>(
            name: "OfferId",
            schema: "orders",
            table: "Baskets",
            type: "character varying(64)",
            maxLength: 64,
            nullable: true,
            oldClrType: typeof(string),
            oldType: "text",
            oldNullable: true);

        migrationBuilder.AlterColumn<string>(
            name: "AddOnCodesCsv",
            schema: "orders",
            table: "Baskets",
            type: "character varying(1024)",
            maxLength: 1024,
            nullable: false,
            oldClrType: typeof(string),
            oldType: "text");

        migrationBuilder.CreateIndex(
            name: "IX_OrderAudit_OrderId",
            schema: "orders",
            table: "OrderAudit",
            column: "OrderId");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_OrderAudit_OrderId",
            schema: "orders",
            table: "OrderAudit");

        migrationBuilder.RenameIndex(
            name: "IX_ReconciliationJobs_TenantId_OrderId_Kind",
            schema: "orders",
            table: "ReconciliationJobs",
            newName: "IX_ReconciliationJobs_Tenant_Order_Kind_Pending");

        migrationBuilder.RenameIndex(
            name: "IX_ReconciliationJobs_Status_DueAt",
            schema: "orders",
            table: "ReconciliationJobs",
            newName: "IX_ReconciliationJobs_Status_Due");

        migrationBuilder.RenameIndex(
            name: "IX_ProviderEventReceipts_AccountId_EventId",
            schema: "orders",
            table: "ProviderEventReceipts",
            newName: "IX_ProviderEventReceipts_Account_Event");

        migrationBuilder.RenameIndex(
            name: "IX_PlacementProbeWork_Terminal_DueAt",
            schema: "orders",
            table: "PlacementProbeWork",
            newName: "IX_PlacementProbeWork_Terminal_Due");

        migrationBuilder.RenameIndex(
            name: "IX_PlacementProbeWork_TenantId_OrderId",
            schema: "orders",
            table: "PlacementProbeWork",
            newName: "IX_PlacementProbeWork_Tenant_Order");

        migrationBuilder.RenameIndex(
            name: "IX_Orders_TenantId_SubjectId_UpdatedOn_SortKey",
            schema: "orders",
            table: "Orders",
            newName: "IX_Orders_Tenant_Subject_Updated_Sort");

        migrationBuilder.RenameIndex(
            name: "IX_Orders_TenantId_ProviderSubscriptionId",
            schema: "orders",
            table: "Orders",
            newName: "IX_Orders_Tenant_Subscription");

        migrationBuilder.RenameIndex(
            name: "IX_Orders_TenantId_ProviderPaymentIntentId",
            schema: "orders",
            table: "Orders",
            newName: "IX_Orders_Tenant_PaymentIntent");

        migrationBuilder.RenameIndex(
            name: "IX_Orders_TenantId_ProviderInvoiceId",
            schema: "orders",
            table: "Orders",
            newName: "IX_Orders_Tenant_Invoice");

        migrationBuilder.RenameIndex(
            name: "IX_Orders_TenantId_ProviderChargeId",
            schema: "orders",
            table: "Orders",
            newName: "IX_Orders_Tenant_Charge");

        migrationBuilder.RenameIndex(
            name: "IX_Orders_TenantId_CheckoutProviderSessionId",
            schema: "orders",
            table: "Orders",
            newName: "IX_Orders_Tenant_Session");

        migrationBuilder.RenameIndex(
            name: "IX_OrderAudit_TenantId_OrderId_OccurredAt",
            schema: "orders",
            table: "OrderAudit",
            newName: "IX_OrderAudit_Tenant_Order_Occurred");

        migrationBuilder.RenameIndex(
            name: "IX_IdempotencyReceipts_TenantId_SubjectId_IdempotencyKey",
            schema: "orders",
            table: "IdempotencyReceipts",
            newName: "IX_IdempotencyReceipts_Tenant_Subject_Key");

        migrationBuilder.AlterColumn<string>(
            name: "TenantId",
            schema: "orders",
            table: "ReconciliationJobs",
            type: "text",
            nullable: false,
            oldClrType: typeof(string),
            oldType: "character varying(64)",
            oldMaxLength: 64);

        migrationBuilder.AlterColumn<string>(
            name: "LastErrorCategory",
            schema: "orders",
            table: "ReconciliationJobs",
            type: "text",
            nullable: true,
            oldClrType: typeof(string),
            oldType: "character varying(64)",
            oldMaxLength: 64,
            oldNullable: true);

        migrationBuilder.AlterColumn<string>(
            name: "TenantId",
            schema: "orders",
            table: "ProviderEventReceipts",
            type: "text",
            nullable: true,
            oldClrType: typeof(string),
            oldType: "character varying(64)",
            oldMaxLength: 64,
            oldNullable: true);

        migrationBuilder.AlterColumn<string>(
            name: "PayloadHash",
            schema: "orders",
            table: "ProviderEventReceipts",
            type: "text",
            nullable: false,
            oldClrType: typeof(string),
            oldType: "character varying(64)",
            oldMaxLength: 64);

        migrationBuilder.AlterColumn<string>(
            name: "LastErrorCategory",
            schema: "orders",
            table: "ProviderEventReceipts",
            type: "text",
            nullable: true,
            oldClrType: typeof(string),
            oldType: "character varying(64)",
            oldMaxLength: 64,
            oldNullable: true);

        migrationBuilder.AlterColumn<string>(
            name: "EventType",
            schema: "orders",
            table: "ProviderEventReceipts",
            type: "text",
            nullable: false,
            oldClrType: typeof(string),
            oldType: "character varying(128)",
            oldMaxLength: 128);

        migrationBuilder.AlterColumn<string>(
            name: "EventId",
            schema: "orders",
            table: "ProviderEventReceipts",
            type: "text",
            nullable: false,
            oldClrType: typeof(string),
            oldType: "character varying(256)",
            oldMaxLength: 256);

        migrationBuilder.AlterColumn<string>(
            name: "AccountId",
            schema: "orders",
            table: "ProviderEventReceipts",
            type: "text",
            nullable: false,
            oldClrType: typeof(string),
            oldType: "character varying(128)",
            oldMaxLength: 128);

        migrationBuilder.AlterColumn<string>(
            name: "TenantId",
            schema: "orders",
            table: "PlacementProbeWork",
            type: "text",
            nullable: false,
            oldClrType: typeof(string),
            oldType: "character varying(64)",
            oldMaxLength: 64);

        migrationBuilder.AlterColumn<string>(
            name: "PlacementId",
            schema: "orders",
            table: "PlacementProbeWork",
            type: "text",
            nullable: false,
            oldClrType: typeof(string),
            oldType: "character varying(64)",
            oldMaxLength: 64);

        migrationBuilder.AlterColumn<string>(
            name: "VerifiedPriceSnapshot",
            schema: "orders",
            table: "Orders",
            type: "text",
            nullable: true,
            oldClrType: typeof(string),
            oldType: "character varying(4096)",
            oldMaxLength: 4096,
            oldNullable: true);

        migrationBuilder.AlterColumn<string>(
            name: "VerifiedPriceKey",
            schema: "orders",
            table: "Orders",
            type: "text",
            nullable: true,
            oldClrType: typeof(string),
            oldType: "character varying(2048)",
            oldMaxLength: 2048,
            oldNullable: true);

        migrationBuilder.AlterColumn<string>(
            name: "TenantId",
            schema: "orders",
            table: "Orders",
            type: "text",
            nullable: false,
            oldClrType: typeof(string),
            oldType: "character varying(64)",
            oldMaxLength: 64);

        migrationBuilder.AlterColumn<string>(
            name: "SubjectId",
            schema: "orders",
            table: "Orders",
            type: "text",
            nullable: false,
            oldClrType: typeof(string),
            oldType: "character varying(128)",
            oldMaxLength: 128);

        migrationBuilder.AlterColumn<string>(
            name: "SortKey",
            schema: "orders",
            table: "Orders",
            type: "text",
            nullable: false,
            oldClrType: typeof(string),
            oldType: "character varying(36)",
            oldMaxLength: 36);

        migrationBuilder.AlterColumn<string>(
            name: "ProviderSubscriptionId",
            schema: "orders",
            table: "Orders",
            type: "text",
            nullable: true,
            oldClrType: typeof(string),
            oldType: "character varying(256)",
            oldMaxLength: 256,
            oldNullable: true);

        migrationBuilder.AlterColumn<string>(
            name: "ProviderPaymentIntentId",
            schema: "orders",
            table: "Orders",
            type: "text",
            nullable: true,
            oldClrType: typeof(string),
            oldType: "character varying(256)",
            oldMaxLength: 256,
            oldNullable: true);

        migrationBuilder.AlterColumn<string>(
            name: "ProviderMode",
            schema: "orders",
            table: "Orders",
            type: "text",
            nullable: true,
            oldClrType: typeof(string),
            oldType: "character varying(16)",
            oldMaxLength: 16,
            oldNullable: true);

        migrationBuilder.AlterColumn<string>(
            name: "ProviderInvoiceId",
            schema: "orders",
            table: "Orders",
            type: "text",
            nullable: true,
            oldClrType: typeof(string),
            oldType: "character varying(256)",
            oldMaxLength: 256,
            oldNullable: true);

        migrationBuilder.AlterColumn<string>(
            name: "ProviderIdempotencyKey",
            schema: "orders",
            table: "Orders",
            type: "text",
            nullable: false,
            oldClrType: typeof(string),
            oldType: "character varying(128)",
            oldMaxLength: 128);

        migrationBuilder.AlterColumn<string>(
            name: "ProviderChargeId",
            schema: "orders",
            table: "Orders",
            type: "text",
            nullable: true,
            oldClrType: typeof(string),
            oldType: "character varying(256)",
            oldMaxLength: 256,
            oldNullable: true);

        migrationBuilder.AlterColumn<string>(
            name: "ProviderAccountId",
            schema: "orders",
            table: "Orders",
            type: "text",
            nullable: true,
            oldClrType: typeof(string),
            oldType: "character varying(128)",
            oldMaxLength: 128,
            oldNullable: true);

        migrationBuilder.AlterColumn<string>(
            name: "ProofPlacementId",
            schema: "orders",
            table: "Orders",
            type: "text",
            nullable: true,
            oldClrType: typeof(string),
            oldType: "character varying(64)",
            oldMaxLength: 64,
            oldNullable: true);

        migrationBuilder.AlterColumn<string>(
            name: "OfferId",
            schema: "orders",
            table: "Orders",
            type: "text",
            nullable: false,
            oldClrType: typeof(string),
            oldType: "character varying(64)",
            oldMaxLength: 64);

        migrationBuilder.AlterColumn<string>(
            name: "LicenseKeyId",
            schema: "orders",
            table: "Orders",
            type: "text",
            nullable: true,
            oldClrType: typeof(string),
            oldType: "character varying(32)",
            oldMaxLength: 32,
            oldNullable: true);

        migrationBuilder.AlterColumn<string>(
            name: "EvidenceReference",
            schema: "orders",
            table: "Orders",
            type: "text",
            nullable: true,
            oldClrType: typeof(string),
            oldType: "character varying(512)",
            oldMaxLength: 512,
            oldNullable: true);

        migrationBuilder.AlterColumn<string>(
            name: "EvidencePlacementId",
            schema: "orders",
            table: "Orders",
            type: "text",
            nullable: true,
            oldClrType: typeof(string),
            oldType: "character varying(64)",
            oldMaxLength: 64,
            oldNullable: true);

        migrationBuilder.AlterColumn<string>(
            name: "DesiredAddOnCodesCsv",
            schema: "orders",
            table: "Orders",
            type: "text",
            nullable: false,
            oldClrType: typeof(string),
            oldType: "character varying(1024)",
            oldMaxLength: 1024);

        migrationBuilder.AlterColumn<string>(
            name: "Currency",
            schema: "orders",
            table: "Orders",
            type: "text",
            nullable: false,
            oldClrType: typeof(string),
            oldType: "character varying(3)",
            oldMaxLength: 3);

        migrationBuilder.AlterColumn<string>(
            name: "CheckoutUrl",
            schema: "orders",
            table: "Orders",
            type: "text",
            nullable: true,
            oldClrType: typeof(string),
            oldType: "character varying(2048)",
            oldMaxLength: 2048,
            oldNullable: true);

        migrationBuilder.AlterColumn<string>(
            name: "CheckoutRecoverySubscriptionId",
            schema: "orders",
            table: "Orders",
            type: "text",
            nullable: true,
            oldClrType: typeof(string),
            oldType: "character varying(256)",
            oldMaxLength: 256,
            oldNullable: true);

        migrationBuilder.AlterColumn<string>(
            name: "CheckoutRecoverySessionId",
            schema: "orders",
            table: "Orders",
            type: "text",
            nullable: true,
            oldClrType: typeof(string),
            oldType: "character varying(256)",
            oldMaxLength: 256,
            oldNullable: true);

        migrationBuilder.AlterColumn<string>(
            name: "CheckoutRecoveryCursor",
            schema: "orders",
            table: "Orders",
            type: "text",
            nullable: true,
            oldClrType: typeof(string),
            oldType: "character varying(256)",
            oldMaxLength: 256,
            oldNullable: true);

        migrationBuilder.AlterColumn<string>(
            name: "CheckoutProviderSessionId",
            schema: "orders",
            table: "Orders",
            type: "text",
            nullable: true,
            oldClrType: typeof(string),
            oldType: "character varying(256)",
            oldMaxLength: 256,
            oldNullable: true);

        migrationBuilder.AlterColumn<string>(
            name: "CheckoutProviderMode",
            schema: "orders",
            table: "Orders",
            type: "text",
            nullable: true,
            oldClrType: typeof(string),
            oldType: "character varying(16)",
            oldMaxLength: 16,
            oldNullable: true);

        migrationBuilder.AlterColumn<string>(
            name: "CheckoutLastErrorCategory",
            schema: "orders",
            table: "Orders",
            type: "text",
            nullable: true,
            oldClrType: typeof(string),
            oldType: "character varying(64)",
            oldMaxLength: 64,
            oldNullable: true);

        migrationBuilder.AlterColumn<string>(
            name: "CatalogPriceSnapshot",
            schema: "orders",
            table: "Orders",
            type: "text",
            nullable: false,
            oldClrType: typeof(string),
            oldType: "character varying(4096)",
            oldMaxLength: 4096);

        migrationBuilder.AlterColumn<string>(
            name: "ApprovalReason",
            schema: "orders",
            table: "Orders",
            type: "text",
            nullable: true,
            oldClrType: typeof(string),
            oldType: "character varying(512)",
            oldMaxLength: 512,
            oldNullable: true);

        migrationBuilder.AlterColumn<string>(
            name: "ApprovalActorId",
            schema: "orders",
            table: "Orders",
            type: "text",
            nullable: true,
            oldClrType: typeof(string),
            oldType: "character varying(128)",
            oldMaxLength: 128,
            oldNullable: true);

        migrationBuilder.AlterColumn<string>(
            name: "AddOnCodesCsv",
            schema: "orders",
            table: "Orders",
            type: "text",
            nullable: false,
            oldClrType: typeof(string),
            oldType: "character varying(1024)",
            oldMaxLength: 1024);

        migrationBuilder.AlterColumn<string>(
            name: "TenantId",
            schema: "orders",
            table: "OrderAudit",
            type: "text",
            nullable: false,
            oldClrType: typeof(string),
            oldType: "character varying(64)",
            oldMaxLength: 64);

        migrationBuilder.AlterColumn<string>(
            name: "Reason",
            schema: "orders",
            table: "OrderAudit",
            type: "text",
            nullable: true,
            oldClrType: typeof(string),
            oldType: "character varying(512)",
            oldMaxLength: 512,
            oldNullable: true);

        migrationBuilder.AlterColumn<string>(
            name: "ActorId",
            schema: "orders",
            table: "OrderAudit",
            type: "text",
            nullable: false,
            oldClrType: typeof(string),
            oldType: "character varying(128)",
            oldMaxLength: 128);

        migrationBuilder.AlterColumn<string>(
            name: "TenantId",
            schema: "orders",
            table: "IdempotencyReceipts",
            type: "text",
            nullable: false,
            oldClrType: typeof(string),
            oldType: "character varying(64)",
            oldMaxLength: 64);

        migrationBuilder.AlterColumn<string>(
            name: "SubjectId",
            schema: "orders",
            table: "IdempotencyReceipts",
            type: "text",
            nullable: false,
            oldClrType: typeof(string),
            oldType: "character varying(128)",
            oldMaxLength: 128);

        migrationBuilder.AlterColumn<string>(
            name: "IdempotencyKey",
            schema: "orders",
            table: "IdempotencyReceipts",
            type: "text",
            nullable: false,
            oldClrType: typeof(string),
            oldType: "character varying(36)",
            oldMaxLength: 36);

        migrationBuilder.AlterColumn<string>(
            name: "TotalCurrency",
            schema: "orders",
            table: "Baskets",
            type: "text",
            nullable: true,
            oldClrType: typeof(string),
            oldType: "character varying(3)",
            oldMaxLength: 3,
            oldNullable: true);

        migrationBuilder.AlterColumn<string>(
            name: "TenantId",
            schema: "orders",
            table: "Baskets",
            type: "text",
            nullable: false,
            oldClrType: typeof(string),
            oldType: "character varying(64)",
            oldMaxLength: 64);

        migrationBuilder.AlterColumn<string>(
            name: "SubjectId",
            schema: "orders",
            table: "Baskets",
            type: "text",
            nullable: false,
            oldClrType: typeof(string),
            oldType: "character varying(128)",
            oldMaxLength: 128);

        migrationBuilder.AlterColumn<string>(
            name: "OfferId",
            schema: "orders",
            table: "Baskets",
            type: "text",
            nullable: true,
            oldClrType: typeof(string),
            oldType: "character varying(64)",
            oldMaxLength: 64,
            oldNullable: true);

        migrationBuilder.AlterColumn<string>(
            name: "AddOnCodesCsv",
            schema: "orders",
            table: "Baskets",
            type: "text",
            nullable: false,
            oldClrType: typeof(string),
            oldType: "character varying(1024)",
            oldMaxLength: 1024);
    }
}
