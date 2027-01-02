using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Teck.Cloud.Commerce.Orders.Infrastructure.Database.Migrations;

/// <inheritdoc />
public partial class _20270101181219_InitialOrders : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.EnsureSchema(
            name: "orders");

        migrationBuilder.CreateTable(
            name: "Baskets",
            schema: "orders",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                TenantId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                SubjectId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                Revision = table.Column<long>(type: "bigint", nullable: false),
                OfferId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                AddOnCodesCsv = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: false),
                TotalAmountMinor = table.Column<long>(type: "bigint", nullable: true),
                TotalCurrency = table.Column<string>(type: "character varying(3)", maxLength: 3, nullable: true),
                CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                CreatedBy = table.Column<string>(type: "text", nullable: true),
                UpdatedOn = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                UpdatedBy = table.Column<string>(type: "text", nullable: true),
                DeletedOn = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                DeletedBy = table.Column<string>(type: "text", nullable: true),
                IsDeleted = table.Column<bool>(type: "boolean", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Baskets", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "IdempotencyReceipts",
            schema: "orders",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                TenantId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                SubjectId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                IdempotencyKey = table.Column<string>(type: "character varying(36)", maxLength: 36, nullable: false),
                BasketRevision = table.Column<long>(type: "bigint", nullable: false),
                OrderId = table.Column<Guid>(type: "uuid", nullable: false),
                CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                CreatedBy = table.Column<string>(type: "text", nullable: true),
                UpdatedOn = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                UpdatedBy = table.Column<string>(type: "text", nullable: true),
                DeletedOn = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                DeletedBy = table.Column<string>(type: "text", nullable: true),
                IsDeleted = table.Column<bool>(type: "boolean", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_IdempotencyReceipts", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "Orders",
            schema: "orders",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                TenantId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                SubjectId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                SubscriptionId = table.Column<Guid>(type: "uuid", nullable: false),
                OfferId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                ProductFamilyId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                Tier = table.Column<int>(type: "integer", nullable: false),
                AddOnCodesCsv = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: false),
                TotalAmountMinor = table.Column<long>(type: "bigint", nullable: false),
                Currency = table.Column<string>(type: "character varying(3)", maxLength: 3, nullable: false),
                Revision = table.Column<long>(type: "bigint", nullable: false),
                SortKey = table.Column<string>(type: "character varying(36)", maxLength: 36, nullable: false),
                CheckoutRequestedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                CheckoutCreateAttempts = table.Column<int>(type: "integer", nullable: false),
                LastCheckoutAttemptAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                CheckoutCreateForbiddenAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                CheckoutCreateDeadline = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                CheckoutLookupOnlyAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                VerifiedPriceSnapshot = table.Column<string>(type: "character varying(4096)", maxLength: 4096, nullable: true),
                CatalogPriceSnapshot = table.Column<string>(type: "character varying(4096)", maxLength: 4096, nullable: false),
                ProviderIdempotencyKey = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                CheckoutProviderSessionId = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                CheckoutUrl = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: true),
                CheckoutExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                CheckoutSessionBoundAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                CheckoutLeaseToken = table.Column<Guid>(type: "uuid", nullable: true),
                CheckoutLeaseUntil = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                CheckoutLastErrorCategory = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                CheckoutProviderMode = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                CheckoutRecoveryWindowStart = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                CheckoutRecoveryWindowEnd = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                CheckoutRecoveryCursor = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                CheckoutRecoverySessionId = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                CheckoutRecoverySubscriptionId = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                ProviderAccountId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                PaymentStatus = table.Column<int>(type: "integer", nullable: false),
                PaidThrough = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                ProviderSubscriptionId = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                ProviderInvoiceId = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                ProviderChargeId = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                ProviderPaymentIntentId = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                ProviderMode = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                VerifiedPriceKey = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: true),
                PaymentVerifiedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                PaymentObservedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                PaymentFenceVersion = table.Column<long>(type: "bigint", nullable: false),
                ApprovalStatus = table.Column<int>(type: "integer", nullable: false),
                ApprovalActorId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                ApprovalReason = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                ApprovalOccurredAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                EvidenceRevision = table.Column<long>(type: "bigint", nullable: false),
                EvidencePlacementId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                EvidenceReference = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                EvidenceRecordedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                FulfillmentStatus = table.Column<int>(type: "integer", nullable: false),
                ProofEvidenceRevision = table.Column<long>(type: "bigint", nullable: false),
                ProofPlacementId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                ProofObservedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                ProofFailureCode = table.Column<int>(type: "integer", nullable: true),
                DesiredRevision = table.Column<long>(type: "bigint", nullable: false),
                DesiredEnabled = table.Column<bool>(type: "boolean", nullable: false),
                DesiredTier = table.Column<int>(type: "integer", nullable: false),
                DesiredAddOnCodesCsv = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: false),
                DesiredNotAfter = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                DesiredUpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                LicenseState = table.Column<int>(type: "integer", nullable: false),
                LicenseRevision = table.Column<long>(type: "bigint", nullable: true),
                LicenseKeyId = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                LicenseExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                AppliedDesiredRevision = table.Column<long>(type: "bigint", nullable: false),
                CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                CreatedBy = table.Column<string>(type: "text", nullable: true),
                UpdatedOn = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                UpdatedBy = table.Column<string>(type: "text", nullable: true),
                DeletedOn = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                DeletedBy = table.Column<string>(type: "text", nullable: true),
                IsDeleted = table.Column<bool>(type: "boolean", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Orders", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "PlacementProbeWork",
            schema: "orders",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                TenantId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                OrderId = table.Column<Guid>(type: "uuid", nullable: false),
                EvidenceRevision = table.Column<long>(type: "bigint", nullable: false),
                PlacementId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                DueAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                LeaseToken = table.Column<Guid>(type: "uuid", nullable: true),
                LeaseUntil = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                Terminal = table.Column<bool>(type: "boolean", nullable: false),
                LastFailureCode = table.Column<int>(type: "integer", nullable: true),
                CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                CreatedBy = table.Column<string>(type: "text", nullable: true),
                UpdatedOn = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                UpdatedBy = table.Column<string>(type: "text", nullable: true),
                DeletedOn = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                DeletedBy = table.Column<string>(type: "text", nullable: true),
                IsDeleted = table.Column<bool>(type: "boolean", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_PlacementProbeWork", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "ProviderEventReceipts",
            schema: "orders",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                AccountId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                EventId = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                EventType = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                PayloadHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                ReceivedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                Status = table.Column<int>(type: "integer", nullable: false),
                Attempts = table.Column<int>(type: "integer", nullable: false),
                ProcessedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                OrderId = table.Column<Guid>(type: "uuid", nullable: true),
                TenantId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                LastErrorCategory = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                CreatedBy = table.Column<string>(type: "text", nullable: true),
                UpdatedOn = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                UpdatedBy = table.Column<string>(type: "text", nullable: true),
                DeletedOn = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                DeletedBy = table.Column<string>(type: "text", nullable: true),
                IsDeleted = table.Column<bool>(type: "boolean", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_ProviderEventReceipts", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "ReconciliationJobs",
            schema: "orders",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                TenantId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                OrderId = table.Column<Guid>(type: "uuid", nullable: false),
                Kind = table.Column<int>(type: "integer", nullable: false),
                ProviderEventReceiptId = table.Column<Guid>(type: "uuid", nullable: true),
                Status = table.Column<int>(type: "integer", nullable: false),
                DueAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                Attempts = table.Column<int>(type: "integer", nullable: false),
                LeaseToken = table.Column<Guid>(type: "uuid", nullable: true),
                LeaseUntil = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                CompletedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                LastErrorCategory = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                CreatedBy = table.Column<string>(type: "text", nullable: true),
                UpdatedOn = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                UpdatedBy = table.Column<string>(type: "text", nullable: true),
                DeletedOn = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                DeletedBy = table.Column<string>(type: "text", nullable: true),
                IsDeleted = table.Column<bool>(type: "boolean", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_ReconciliationJobs", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "OrderAudit",
            schema: "orders",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                TenantId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                OrderId = table.Column<Guid>(type: "uuid", nullable: false),
                ActorId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                Action = table.Column<int>(type: "integer", nullable: false),
                Reason = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                OccurredAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                CreatedBy = table.Column<string>(type: "text", nullable: true),
                UpdatedOn = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                UpdatedBy = table.Column<string>(type: "text", nullable: true),
                DeletedOn = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                DeletedBy = table.Column<string>(type: "text", nullable: true),
                IsDeleted = table.Column<bool>(type: "boolean", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_OrderAudit", x => x.Id);
                table.ForeignKey(
                    name: "FK_OrderAudit_Orders_OrderId",
                    column: x => x.OrderId,
                    principalSchema: "orders",
                    principalTable: "Orders",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateIndex(
            name: "IX_Baskets_TenantId_SubjectId",
            schema: "orders",
            table: "Baskets",
            columns: new[] { "TenantId", "SubjectId" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_IdempotencyReceipts_OrderId",
            schema: "orders",
            table: "IdempotencyReceipts",
            column: "OrderId");

        migrationBuilder.CreateIndex(
            name: "IX_IdempotencyReceipts_TenantId_SubjectId_IdempotencyKey",
            schema: "orders",
            table: "IdempotencyReceipts",
            columns: new[] { "TenantId", "SubjectId", "IdempotencyKey" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_OrderAudit_OrderId",
            schema: "orders",
            table: "OrderAudit",
            column: "OrderId");

        migrationBuilder.CreateIndex(
            name: "IX_OrderAudit_TenantId_OrderId_OccurredAt",
            schema: "orders",
            table: "OrderAudit",
            columns: new[] { "TenantId", "OrderId", "OccurredAt" });

        migrationBuilder.CreateIndex(
            name: "IX_Orders_DesiredEnabled",
            schema: "orders",
            table: "Orders",
            column: "DesiredEnabled");

        migrationBuilder.CreateIndex(
            name: "IX_Orders_TenantId_CheckoutProviderSessionId",
            schema: "orders",
            table: "Orders",
            columns: new[] { "TenantId", "CheckoutProviderSessionId" });

        migrationBuilder.CreateIndex(
            name: "IX_Orders_TenantId_ProviderChargeId",
            schema: "orders",
            table: "Orders",
            columns: new[] { "TenantId", "ProviderChargeId" });

        migrationBuilder.CreateIndex(
            name: "IX_Orders_TenantId_ProviderInvoiceId",
            schema: "orders",
            table: "Orders",
            columns: new[] { "TenantId", "ProviderInvoiceId" });

        migrationBuilder.CreateIndex(
            name: "IX_Orders_TenantId_ProviderPaymentIntentId",
            schema: "orders",
            table: "Orders",
            columns: new[] { "TenantId", "ProviderPaymentIntentId" });

        migrationBuilder.CreateIndex(
            name: "IX_Orders_TenantId_ProviderSubscriptionId",
            schema: "orders",
            table: "Orders",
            columns: new[] { "TenantId", "ProviderSubscriptionId" });

        migrationBuilder.CreateIndex(
            name: "IX_Orders_TenantId_SubjectId_UpdatedOn_SortKey",
            schema: "orders",
            table: "Orders",
            columns: new[] { "TenantId", "SubjectId", "UpdatedOn", "SortKey" });

        migrationBuilder.CreateIndex(
            name: "IX_PlacementProbeWork_TenantId_OrderId",
            schema: "orders",
            table: "PlacementProbeWork",
            columns: new[] { "TenantId", "OrderId" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_PlacementProbeWork_Terminal_DueAt",
            schema: "orders",
            table: "PlacementProbeWork",
            columns: new[] { "Terminal", "DueAt" });

        migrationBuilder.CreateIndex(
            name: "IX_ProviderEventReceipts_AccountId_EventId",
            schema: "orders",
            table: "ProviderEventReceipts",
            columns: new[] { "AccountId", "EventId" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_ProviderEventReceipts_OrderId",
            schema: "orders",
            table: "ProviderEventReceipts",
            column: "OrderId");

        migrationBuilder.CreateIndex(
            name: "IX_ReconciliationJobs_ProviderEventReceiptId",
            schema: "orders",
            table: "ReconciliationJobs",
            column: "ProviderEventReceiptId");

        migrationBuilder.CreateIndex(
            name: "IX_ReconciliationJobs_Status_DueAt",
            schema: "orders",
            table: "ReconciliationJobs",
            columns: new[] { "Status", "DueAt" });

        migrationBuilder.CreateIndex(
            name: "IX_ReconciliationJobs_TenantId_OrderId_Kind",
            schema: "orders",
            table: "ReconciliationJobs",
            columns: new[] { "TenantId", "OrderId", "Kind" },
            unique: true,
            filter: "\"Status\" = 1");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "Baskets",
            schema: "orders");

        migrationBuilder.DropTable(
            name: "IdempotencyReceipts",
            schema: "orders");

        migrationBuilder.DropTable(
            name: "OrderAudit",
            schema: "orders");

        migrationBuilder.DropTable(
            name: "PlacementProbeWork",
            schema: "orders");

        migrationBuilder.DropTable(
            name: "ProviderEventReceipts",
            schema: "orders");

        migrationBuilder.DropTable(
            name: "ReconciliationJobs",
            schema: "orders");

        migrationBuilder.DropTable(
            name: "Orders",
            schema: "orders");
    }
}
