using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using Commerce.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Options;
using Npgsql;
using SharedKernel.Core.MultiTenancy;
using SharedKernel.Persistence.Database;
using Shouldly;
using Teck.Cloud.Commerce.Orders.Application.Orders.Billing;
using Teck.Cloud.Commerce.Orders.Application.Orders.Features.GetCustomerOrder.V1;
using Teck.Cloud.Commerce.Orders.Application.Orders.Identity;
using Teck.Cloud.Commerce.Orders.Application.Orders.Ports;
using Teck.Cloud.Commerce.Orders.Application.Orders.ReadModels;
using Teck.Cloud.Commerce.Orders.Application.Orders.Responses;
using Teck.Cloud.Commerce.Orders.Application.Orders.Settings;
using Teck.Cloud.Commerce.Orders.Domain.Common;
using Teck.Cloud.Commerce.Orders.Infrastructure.Database;
using Xunit;

namespace Commerce.IntegrationTests.Tests;

/// <summary>Exercises the two migration executables against isolated, existing PostgreSQL primaries.</summary>
/// <param name="postgres">Class-owned real PostgreSQL servers.</param>
public sealed class CommerceMessagingSchemaMigrationTests(CommercePostgresFixture postgres) : IClassFixture<CommercePostgresFixture>
{
    private const string Custom = "regional_orders";
    private const string Rejected = "messaging catalog";
    private const string OrdersBusinessMigration = "20261209030000_RestoreProvableNoDispatchCheckout";
    private const string OrdersAlignmentMigration = "20261228141207_AlignOrdersWriteModel";
    private const string OrdersFamilyMigration = "20261228181345_AddOrderProductFamily";
    private const string StaffGrantMigration = "20261231175636_AddOrdersStaffTenantGrants";
    private const string LegacyCompatibilityEntry = "20261217000000_AddOrdersMessagingCompatibility";
    private const string LegacyCompatibilityVersion = "10.0.15";
    private const string MigrationTenant = "migration-tenant";
    private const string MigrationSubject = "migration-subject";
    private const string OldOrderColumns =
        "\"Id\", \"AddOnCodesCsv\", \"AppliedDesiredRevision\", \"ApprovalActorId\", \"ApprovalOccurredAt\", " +
        "\"ApprovalReason\", \"ApprovalStatus\", \"CatalogPriceSnapshot\", \"CheckoutCreateAttempts\", " +
        "\"CheckoutCreateDeadline\", \"CheckoutCreateForbiddenAt\", \"CheckoutExpiresAt\", " +
        "\"CheckoutLastErrorCategory\", \"CheckoutLeaseToken\", \"CheckoutLeaseUntil\", \"CheckoutLookupOnlyAt\", " +
        "\"CheckoutProviderMode\", \"CheckoutProviderSessionId\", \"CheckoutRecoveryCursor\", " +
        "\"CheckoutRecoverySessionId\", \"CheckoutRecoverySubscriptionId\", \"CheckoutRecoveryWindowEnd\", " +
        "\"CheckoutRecoveryWindowStart\", \"CheckoutRequestedAt\", \"CheckoutSessionBoundAt\", \"CheckoutUrl\", " +
        "\"CreatedAt\", \"CreatedBy\", \"Currency\", \"DeletedBy\", \"DeletedOn\", \"DesiredAddOnCodesCsv\", " +
        "\"DesiredEnabled\", \"DesiredNotAfter\", \"DesiredRevision\", \"DesiredTier\", \"DesiredUpdatedAt\", " +
        "\"EvidencePlacementId\", \"EvidenceRecordedAt\", \"EvidenceReference\", \"EvidenceRevision\", " +
        "\"FulfillmentStatus\", \"IsDeleted\", \"LastCheckoutAttemptAt\", \"LicenseExpiresAt\", \"LicenseKeyId\", " +
        "\"LicenseRevision\", \"LicenseState\", \"OfferId\", \"PaidThrough\", \"PaymentFenceVersion\", " +
        "\"PaymentObservedAt\", \"PaymentStatus\", \"PaymentVerifiedAt\", \"ProofEvidenceRevision\", " +
        "\"ProofFailureCode\", \"ProofObservedAt\", \"ProofPlacementId\", \"ProviderAccountId\", " +
        "\"ProviderChargeId\", \"ProviderIdempotencyKey\", \"ProviderInvoiceId\", \"ProviderMode\", " +
        "\"ProviderPaymentIntentId\", \"ProviderSubscriptionId\", \"Revision\", \"SortKey\", \"SubjectId\", " +
        "\"SubscriptionId\", \"TenantId\", \"Tier\", \"TotalAmountMinor\", \"UpdatedBy\", \"UpdatedOn\", " +
        "\"VerifiedPriceKey\", \"VerifiedPriceSnapshot\"";

    private const string OldOrderValues =
        "$1, '', 0, NULL, NULL, " +
        "NULL, 0, $11, 0, " +
        "NULL, NULL, NULL, " +
        "NULL, NULL, NULL, NULL, " +
        "NULL, NULL, NULL, " +
        "NULL, NULL, NULL, " +
        "NULL, $2, NULL, NULL, " +
        "$2, NULL, 'USD', NULL, NULL, '', " +
        "FALSE, NULL, 0, $3, NULL, " +
        "NULL, NULL, NULL, 0, " +
        "0, FALSE, NULL, NULL, NULL, " +
        "NULL, 0, $4, NULL, 0, " +
        "NULL, 0, NULL, 0, " +
        "NULL, NULL, NULL, NULL, " +
        "NULL, $5, NULL, NULL, " +
        "NULL, NULL, 1, $6, $7, " +
        "$8, $9, $3, $10, NULL, NULL, " +
        "NULL, $12";

    private const string OldOrderInsert = "INSERT INTO orders.\"Orders\" (" + OldOrderColumns + ") VALUES (" + OldOrderValues + ");";

    private const string OldOrderUpdate =
        "UPDATE orders.\"Orders\" SET \"UpdatedOn\" = $2, \"UpdatedBy\" = 'old-writer', \"Revision\" = 2, " +
        "\"ApprovalStatus\" = 1, \"ApprovalActorId\" = 'old-writer', \"ApprovalReason\" = 'old-shape-update', " +
        "\"ApprovalOccurredAt\" = $3 WHERE \"Id\" = $1 AND \"TenantId\" = 'migration-tenant' AND \"Revision\" = 1 " +
        "AND \"CheckoutLeaseToken\" IS NULL AND \"PaymentFenceVersion\" = 0 AND \"PaymentObservedAt\" IS NULL";

    private const string CaptureOrderFamily =
        "UPDATE orders.\"Orders\" SET \"ProductFamilyId\" = $1 WHERE \"Id\" = $2 AND \"TenantId\" = 'migration-tenant' AND \"Revision\" = 1";

    /// <summary>Old unrestricted values must never be silently truncated when applying write-model limits.</summary>
    /// <returns>The verification task.</returns>
    [Fact]
    public async Task LegacyOrdersRejectsOverlongValuesWithoutTruncation()
    {
        using var deadline = Deadline();
        var database = await CreateAsync(orders: true, schema: null, deadline.Token).ConfigureAwait(true);
        await using var lifetime = database.ConfigureAwait(true);
        await database.SeedLegacyOrdersAsync(OrdersBusinessMigration).ConfigureAwait(true);
        await database.ExecuteAsync(static sql => sql.CommandText =
            """UPDATE orders."Baskets" SET "SubjectId" = repeat('x', 129)""").ConfigureAwait(true);
        var before = await database.BusinessRowsAsync().ConfigureAwait(true);
        before.ShouldNotBeNull().ShouldContain(new string('x', 129));
        var history = await database.HistoryAsync().ConfigureAwait(true);
        await database.MigrateAsync(PostgresErrorCodes.StringDataRightTruncation).ConfigureAwait(true);
        (await database.BusinessRowsAsync().ConfigureAwait(true)).ShouldBe(before);
        (await database.HistoryAsync().ConfigureAwait(true)).ShouldBe(history);

        await database.ExecuteAsync(static sql => sql.CommandText =
            """UPDATE orders."Baskets" SET "SubjectId" = 'corrected-customer'""").ConfigureAwait(true);
        await database.MigrateAsync().ConfigureAwait(true);
        (await database.BusinessRowsAsync().ConfigureAwait(true)).ShouldNotBeNull().ShouldContain("corrected-customer");
        (await database.HistoryAsync().ConfigureAwait(true)).ShouldNotBeNull().ShouldContain("AlignOrdersWriteModel");
        await AssertNoOpAsync(database).ConfigureAwait(true);
    }

#pragma warning disable MA0051 // The populated upgrade witness verifies every retained history, business and messaging invariant in one ordered scenario.
    /// <summary>A populated pre-grant Orders primary upgrades additively without history, data or message drift.</summary>
    /// <returns>The populated upgrade assertion task.</returns>
    [Fact]
    public async Task PopulatedPreGrantOrdersUpgradesToStaffAuthorityWithoutHistoryOrMessageDrift()
    {
        using var deadline = Deadline();
        var database = await CreateAsync(orders: true, schema: null, deadline.Token).ConfigureAwait(true);
        await using var lifetime = database.ConfigureAwait(true);
        await database.SeedLegacyOrdersAsync(OrdersFamilyMigration).ConfigureAwait(true);
        var orderId = Guid.NewGuid();
        (await InsertOldOrderAsync(
            database,
            orderId,
            CommerceTestConfiguration.SharedOfferId,
            tier: 1,
            totalAmountMinor: 1_000,
            createdAt: "2026-01-15T12:00:00Z",
            providerKey: "checkout-staff-grants",
            deadline.Token).ConfigureAwait(true)).ShouldBe(1);
        await database.SeedAsync(database.Schema).ConfigureAwait(true);
        var business = await database.BusinessRowsAsync().ConfigureAwait(true);
        _ = business.ShouldNotBeNull();
        var orderRows = await database.OrderRowsAsync().ConfigureAwait(true);
        _ = orderRows.ShouldNotBeNull();
        var purchaseFacts = await PurchaseFactsAsync(database, orderId, deadline.Token).ConfigureAwait(true);
        _ = purchaseFacts.ShouldNotBeNull();
        var beforeHistory = await database.HistoryAsync().ConfigureAwait(true);
        _ = beforeHistory.ShouldNotBeNull();
        beforeHistory.ShouldContain(OrdersFamilyMigration);
        beforeHistory.ShouldNotContain(StaffGrantMigration);
        var messages = await database.RowsAsync(database.Schema).ConfigureAwait(true);
        var beforeCatalog = await database.CatalogAsync(database.Schema).ConfigureAwait(true);
        _ = beforeCatalog.ShouldNotBeNull();
        (await database.ScalarTextAsync(static sql => sql.CommandText = "SELECT (to_regclass('orders_authorization.\"StaffGrants\"') IS NULL)::text").ConfigureAwait(true)).ShouldBe("true");
        (await database.ScalarTextAsync(static sql => sql.CommandText = "SELECT (to_regprocedure('orders_authorization.grant_staff_permission(text,text,text,text,text,text)') IS NULL)::text").ConfigureAwait(true)).ShouldBe("true");

        await database.MigrateAsync().ConfigureAwait(true);

        var afterHistory = await database.HistoryAsync().ConfigureAwait(true);
        _ = afterHistory.ShouldNotBeNull();
        afterHistory.ShouldContain(StaffGrantMigration);
        afterHistory.ShouldNotContain("MessagingCompatibility");
        foreach (var prior in new[] { "20261127000000_InitialOrders", OrdersAlignmentMigration, OrdersFamilyMigration })
        {
            afterHistory.ShouldContain(prior);
        }

        (await database.BusinessRowsAsync().ConfigureAwait(true)).ShouldBe(business);
        (await database.OrderRowsAsync().ConfigureAwait(true)).ShouldBe(orderRows);
        (await PurchaseFactsAsync(database, orderId, deadline.Token).ConfigureAwait(true)).ShouldBe(purchaseFacts);
        (await database.RowsAsync(database.Schema).ConfigureAwait(true)).ShouldBe(messages);
        (await database.CatalogAsync(database.Schema).ConfigureAwait(true)).ShouldNotBeNullOrEmpty();
        (await database.ScalarTextAsync(static sql => sql.CommandText = "SELECT count(*)::text FROM orders_authorization.\"StaffGrants\"").ConfigureAwait(true)).ShouldBe("0");
        (await database.ScalarTextAsync(static sql => sql.CommandText = "SELECT count(*)::text FROM orders_authorization.\"StaffGrantAudit\"").ConfigureAwait(true)).ShouldBe("0");
        await AssertStaffGrantSchemaAsync(database).ConfigureAwait(true);

        await AssertNoOpAsync(database).ConfigureAwait(true);
        (await database.BusinessRowsAsync().ConfigureAwait(true)).ShouldBe(business);
        (await database.OrderRowsAsync().ConfigureAwait(true)).ShouldBe(orderRows);
        (await PurchaseFactsAsync(database, orderId, deadline.Token).ConfigureAwait(true)).ShouldBe(purchaseFacts);
        (await database.RowsAsync(database.Schema).ConfigureAwait(true)).ShouldBe(messages);
        (await database.HistoryAsync().ConfigureAwait(true)).ShouldBe(afterHistory);
        (await database.ScalarTextAsync(static sql => sql.CommandText = "SELECT count(*)::text FROM orders_authorization.\"StaffGrants\"").ConfigureAwait(true)).ShouldBe("0");
    }
#pragma warning restore MA0051

    /// <summary>Fresh stores use the configured schema and stay bound across reruns.</summary>
    /// <param name="orders">Whether to use Orders instead of Licensing.</param>
    /// <param name="schema">Optional Orders schema override.</param>
    /// <returns>The verification task.</returns>
    [Theory]
    [InlineData(true, null)]
    [InlineData(false, null)]
    [InlineData(true, Custom)]
    public async Task FreshPrimaryBindsExactlyOnce(bool orders, string? schema)
    {
        using var deadline = Deadline();
        var database = await CreateAsync(orders, schema, deadline.Token).ConfigureAwait(true);
        await using var lifetime = database.ConfigureAwait(true);
        var read = orders ? postgres.Orders.ConnectionString : postgres.Licensing.ConnectionString;
        var standby = postgres.DedicatedStandby.ConnectionString;
        var readBefore = await Db.TextAsync(read, CommerceMessagingStoreSql.CatalogSnapshot, deadline.Token).ConfigureAwait(true);
        var standbyBefore = await WaitForTextAsync(standby, CommerceMessagingStoreSql.CatalogSnapshot, deadline.Token).ConfigureAwait(true);
        var unrelated = await database.CatalogAsync("reference").ConfigureAwait(true);
        await database.MigrateAsync().ConfigureAwait(true);
        await AssertNoOpAsync(database).ConfigureAwait(true);
        using var withStandby = database.Start("migration-standby", schema, standby);
        await withStandby.ExpectExitAsync(rejection: null, deadline.Token).ConfigureAwait(true);
        (await Db.TextAsync(read, CommerceMessagingStoreSql.CatalogSnapshot, deadline.Token).ConfigureAwait(true)).ShouldBe(readBefore);
        (await Db.TextAsync(standby, CommerceMessagingStoreSql.CatalogSnapshot, deadline.Token).ConfigureAwait(true)).ShouldBe(standbyBefore);
        (await database.CatalogAsync("reference").ConfigureAwait(true)).ShouldBe(unrelated);
        if (schema is not null)
        {
            using var retarget = database.Start("migration-retarget", schema: null);
            await retarget.ExpectExitAsync(Rejected, deadline.Token).ConfigureAwait(true);
            (await database.CatalogAsync("orders_messaging").ConfigureAwait(true)).ShouldBeNull();
            await database.AssertCurrentAsync().ConfigureAwait(true);
        }
    }

    /// <summary>Invalid explicit targets must not silently provision the default or run business migrations.</summary>
    /// <returns>The verification task.</returns>
    [Fact]
    public async Task InvalidSchemaFailsBeforeAnyDdl()
    {
        using var deadline = Deadline();
        var database = await CreateAsync(orders: true, schema: null, deadline.Token).ConfigureAwait(true);
        await using var lifetime = database.ConfigureAwait(true);
        foreach (var target in new[] { string.Empty, "BadName", "x.y", "a\"b", new string('a', 64) })
        {
            using var process = database.Start("migration-invalid", target);
            await process.ExpectExitAsync("CommerceOrders:MessagingSchema", deadline.Token).ConfigureAwait(true);
        }

        using var reserved = database.Start("migration-reserved", database.Owner);
        await reserved.ExpectExitAsync("business schema 'orders'", deadline.Token).ConfigureAwait(true);
        using var authorizationReserved = database.Start("migration-authorization-reserved", "orders_authorization");
        await authorizationReserved.ExpectExitAsync("reserved Orders authorization schema 'orders_authorization'", deadline.Token).ConfigureAwait(true);
        (await database.HistoryTableAsync().ConfigureAwait(true)).ShouldBeNull();
        (await database.BusinessSchemaAsync().ConfigureAwait(true)).ShouldBeNull();
        (await database.CatalogAsync(database.Schema).ConfigureAwait(true)).ShouldBeNull();
    }

    /// <summary>The migration process uses the runtime's file locations and setting precedence.</summary>
    /// <param name="source">The highest-priority configuration source enabled for the test.</param>
    /// <param name="schema">The expected durable Orders messaging schema.</param>
    /// <returns>The verification task.</returns>
    [Theory]
    [InlineData("base", "orders_from_base")]
    [InlineData("aspnetcore", "orders_from_aspnetcore")]
    [InlineData("dotnet", "orders_from_dotnet")]
    [InlineData("bootstrap", "orders_from_bootstrap")]
    [InlineData("environment", "orders_from_environment")]
    [InlineData("command-line", "orders_from_command_line")]
    public async Task ProcessBindsTheRuntimeConfiguredSchema(string source, string schema)
    {
        using var deadline = Deadline();
        var database = await CreateAsync(orders: true, schema, deadline.Token).ConfigureAwait(true);
        await using var lifetime = database.ConfigureAwait(true);
        var settings = Directory.CreateTempSubdirectory("commerce-migration-");
        try
        {
            var aspnetRoot = settings.CreateSubdirectory("aspnetcore").FullName;
            var dotnetRoot = settings.CreateSubdirectory("dotnet").FullName;
            var cliRoot = settings.CreateSubdirectory("cli").FullName;
            await WriteSchemaSettingAsync(settings.FullName, "appsettings.json", "orders_from_base", deadline.Token).ConfigureAwait(true);
            await WriteSchemaSettingAsync(aspnetRoot, "appsettings.AspNet.json", "orders_from_aspnetcore", deadline.Token).ConfigureAwait(true);
            await WriteSchemaSettingAsync(dotnetRoot, "appsettings.DotNet.json", "orders_from_dotnet", deadline.Token).ConfigureAwait(true);
            await WriteSchemaSettingAsync(cliRoot, "appsettings.CommandLine.json", "orders_from_bootstrap", deadline.Token).ConfigureAwait(true);
            using var process = database.Start("migration-file-settings", schema: null, configure: info =>
                ConfigureProcessSettings(info, source, settings.FullName, aspnetRoot, dotnetRoot, cliRoot));
            await process.ExpectExitAsync(rejection: null, deadline.Token).ConfigureAwait(true);
            await database.AssertCurrentAsync().ConfigureAwait(true);
            (await database.CatalogAsync("orders_messaging").ConfigureAwait(true)).ShouldBeNull();
        }
        finally
        {
            settings.Delete(recursive: true);
        }
    }

    /// <summary>Existing business history stays in its schema even when public is first in search_path.</summary>
    /// <param name="orders">Whether to use Orders instead of Licensing.</param>
    /// <param name="pending">Whether one real Orders EF migration still needs its history row applied.</param>
    /// <returns>The verification task.</returns>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task VisibleHistoryRemainsInTheBusinessSchema(bool orders, bool pending)
    {
        using var deadline = Deadline();
        var database = await CreateAsync(orders, schema: null, deadline.Token).ConfigureAwait(true);
        await using var lifetime = database.ConfigureAwait(true);
        await database.SeedPriorAsync().ConfigureAwait(true);
        await database.MoveHistoryAndSeedBusinessAsync().ConfigureAwait(true);
        var history = await database.HistoryAsync(database.Owner).ConfigureAwait(true);
        _ = history.ShouldNotBeNull();
        if (pending)
        {
            await database.ExecuteAsync(static sql =>
            {
                sql.CommandText = "DELETE FROM orders.\"__EFMigrationsHistory\" WHERE \"MigrationId\"=$1";
                _ = sql.Parameters.AddWithValue(OrdersBusinessMigration);
            }).ConfigureAwait(true);
            var pendingHistory = await database.HistoryAsync(database.Owner).ConfigureAwait(true);
            pendingHistory.ShouldNotBeNull().ShouldNotContain(OrdersBusinessMigration);
        }

        var business = await database.BusinessRowsAsync().ConfigureAwait(true);
        business.ShouldNotBeNullOrEmpty();
        var rows = await database.RowsAsync(database.Schema).ConfigureAwait(true);
        var searchPath = "public," + database.Owner;
        await database.MigrateAsync(searchPath: searchPath).ConfigureAwait(true);
        await AssertNoOpAsync(database, database.Owner, searchPath).ConfigureAwait(true);
        (await database.HistoryTableAsync().ConfigureAwait(true)).ShouldBeNull();
        (await database.HistoryAsync(database.Owner).ConfigureAwait(true)).ShouldBe(history);
        (await database.BusinessRowsAsync().ConfigureAwait(true)).ShouldBe(business);
        (await database.RowsAsync(database.Schema).ConfigureAwait(true)).ShouldBe(rows);
    }

    /// <summary>Invisible or ambiguous history rejects the migration without touching either catalog or data.</summary>
    /// <param name="orders">Whether to use Orders instead of Licensing.</param>
    /// <param name="duplicate">Whether public also contains a history table.</param>
    /// <returns>The verification task.</returns>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task UnsafeHistoryPlacementRejectsBeforeWrites(bool orders, bool duplicate)
    {
        using var deadline = Deadline();
        var database = await CreateAsync(orders, schema: null, deadline.Token).ConfigureAwait(true);
        await using var lifetime = database.ConfigureAwait(true);
        await database.SeedPriorAsync().ConfigureAwait(true);
        await database.MoveHistoryAndSeedBusinessAsync().ConfigureAwait(true);
        if (duplicate)
        {
            await database.CopyHistoryToPublicAsync().ConfigureAwait(true);
        }

        var snapshot = await database.SnapshotAsync().ConfigureAwait(true);
        var business = await database.BusinessRowsAsync().ConfigureAwait(true);
        var history = await database.HistoryAsync(database.Owner).ConfigureAwait(true);
        var publicHistory = duplicate ? await database.HistoryAsync().ConfigureAwait(true) : null;
        var rows = await database.RowsAsync(database.Schema).ConfigureAwait(true);
        await database.MigrateAsync(
            duplicate ? "Multiple __EFMigrationsHistory tables" : "outside the connection's effective search_path",
            searchPath: duplicate ? "public," + database.Owner : "public").ConfigureAwait(true);
        (await database.SnapshotAsync().ConfigureAwait(true)).ShouldBe(snapshot);
        (await database.BusinessRowsAsync().ConfigureAwait(true)).ShouldBe(business);
        (await database.HistoryAsync(database.Owner).ConfigureAwait(true)).ShouldBe(history);
        (await database.RowsAsync(database.Schema).ConfigureAwait(true)).ShouldBe(rows);
        if (duplicate)
        {
            (await database.HistoryAsync().ConfigureAwait(true)).ShouldBe(publicHistory);
        }
        else
        {
            (await database.HistoryTableAsync().ConfigureAwait(true)).ShouldBeNull();
        }
    }

    /// <summary>A swapped primary rejects the other service even when only its messaging schema identifies the owner.</summary>
    /// <param name="orders">Whether Orders owns the populated primary.</param>
    /// <param name="current">Whether the populated store has already expanded.</param>
    /// <param name="withoutHistory">Whether to remove EF history before launching the other service.</param>
    /// <returns>The verification task.</returns>
    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, true)]
    [InlineData(false, true, true)]
    public async Task SwappedPrimaryRejectsBeforeWrites(bool orders, bool current, bool withoutHistory)
    {
        using var deadline = Deadline();
        var database = await CreateAsync(orders, schema: null, deadline.Token).ConfigureAwait(true);
        await using var lifetime = database.ConfigureAwait(true);
        await database.SeedPriorAsync().ConfigureAwait(true);
        await database.SeedBusinessAsync().ConfigureAwait(true);
        if (current)
        {
            await database.MigrateAsync().ConfigureAwait(true);
            await database.AssertCurrentAsync().ConfigureAwait(true);
        }

        if (withoutHistory)
        {
            await database.ExecuteAsync(static sql => sql.CommandText = "DROP TABLE public.\"__EFMigrationsHistory\"").ConfigureAwait(true);
        }

        var requester = orders ? "licensing" : "orders";
        var target = orders ? "licensing_messages" : "orders_messaging";
        var initial = orders ? "20261127000000_InitialOrders" : "20261127120000_InitialLicensing";
        var snapshot = await database.SnapshotAsync().ConfigureAwait(true);
        var catalog = await database.CatalogAsync(database.Schema).ConfigureAwait(true);
        catalog.ShouldNotBeNullOrEmpty();
        var history = withoutHistory ? null : await database.HistoryAsync().ConfigureAwait(true);
        var rows = await database.RowsAsync(database.Schema).ConfigureAwait(true);
        var business = await database.BusinessRowsAsync().ConfigureAwait(true);
        business.ShouldNotBeNullOrEmpty();

        using var process = database.StartSibling();
        await process.ExpectExitAsync(Rejected, deadline.Token).ConfigureAwait(true);
        (await database.SnapshotAsync().ConfigureAwait(true)).ShouldBe(snapshot);
        (await database.SchemaAsync(requester).ConfigureAwait(true)).ShouldBeNull();
        (await database.SchemaAsync(target).ConfigureAwait(true)).ShouldBeNull();
        (await database.CatalogAsync(target).ConfigureAwait(true)).ShouldBeNull();
        (await database.CatalogAsync(database.Schema).ConfigureAwait(true)).ShouldBe(catalog);
        (await database.RowsAsync(database.Schema).ConfigureAwait(true)).ShouldBe(rows);
        (await database.BusinessRowsAsync().ConfigureAwait(true)).ShouldBe(business);
        if (withoutHistory)
        {
            snapshot.ShouldNotBeNull().ShouldNotContain("__EFMigrationsHistory");
            (await database.HistoryTableAsync().ConfigureAwait(true)).ShouldBeNull();
        }
        else
        {
            history.ShouldNotBeNull().ShouldContain(initial);
            (await database.HistoryAsync().ConfigureAwait(true)).ShouldBe(history);
        }
    }

    /// <summary>EF leaves retired history entries intact without a service-specific allowlist.</summary>
    /// <param name="orders">Whether to migrate Orders.</param>
    /// <returns>The verification task.</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LegacyHistoryEntryRemainsUntouched(bool orders)
    {
        using var deadline = Deadline();
        var database = await CreateAsync(orders, schema: null, deadline.Token).ConfigureAwait(true);
        await using var lifetime = database.ConfigureAwait(true);
        await database.MigrateAsync().ConfigureAwait(true);
        await database.ExecuteAsync(static sql => sql.CommandText =
            """INSERT INTO public."__EFMigrationsHistory" ("MigrationId","ProductVersion") VALUES ('RetiredHistoryEntry','10.0.15')""").ConfigureAwait(true);

        var history = await database.HistoryAsync().ConfigureAwait(true);
        await database.MigrateAsync().ConfigureAwait(true);
        (await database.HistoryAsync().ConfigureAwait(true)).ShouldBe(history);
    }

    /// <summary>First-time history cannot be created inside a populated messaging catalog.</summary>
    /// <param name="orders">Whether to use Orders instead of Licensing.</param>
    /// <returns>The verification task.</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MessagingFirstRejectsBeforeCreatingHistory(bool orders)
    {
        using var deadline = Deadline();
        var database = await CreateAsync(orders, schema: null, deadline.Token).ConfigureAwait(true);
        await using var lifetime = database.ConfigureAwait(true);
        await database.SeedAsync(database.Schema).ConfigureAwait(true);
        var prior = await database.CatalogAsync(database.Schema).ConfigureAwait(true);
        prior.ShouldNotBeNullOrEmpty();
        var rows = await database.RowsAsync(database.Schema).ConfigureAwait(true);
        var snapshot = await database.SnapshotAsync().ConfigureAwait(true);
        snapshot.ShouldNotBeNull().ShouldNotContain("__EFMigrationsHistory");
        await database.MigrateAsync(Rejected, database.Schema + ",public").ConfigureAwait(true);
        (await database.SnapshotAsync().ConfigureAwait(true)).ShouldBe(snapshot);
        (await database.HistoryTableAsync().ConfigureAwait(true)).ShouldBeNull();
        (await database.HistoryTableAsync(database.Schema).ConfigureAwait(true)).ShouldBeNull();
        (await database.BusinessSchemaAsync().ConfigureAwait(true)).ShouldBeNull();
        (await database.CatalogAsync(database.Schema).ConfigureAwait(true)).ShouldBe(prior);
        (await database.RowsAsync(database.Schema).ConfigureAwait(true)).ShouldBe(rows);
    }

    /// <summary>A prior catalog can expand alongside first-time business migrations when public receives history.</summary>
    /// <param name="orders">Whether to use Orders instead of Licensing.</param>
    /// <returns>The verification task.</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PublicFirstCreatesHistoryOutsidePriorCatalog(bool orders)
    {
        using var deadline = Deadline();
        var database = await CreateAsync(orders, schema: null, deadline.Token).ConfigureAwait(true);
        await using var lifetime = database.ConfigureAwait(true);
        await database.SeedAsync(database.Schema).ConfigureAwait(true);
        (await database.HistoryTableAsync().ConfigureAwait(true)).ShouldBeNull();
        (await database.BusinessSchemaAsync().ConfigureAwait(true)).ShouldBeNull();
        var rows = await database.RowsAsync(database.Schema).ConfigureAwait(true);
        var searchPath = "public," + database.Schema;
        await database.MigrateAsync(searchPath: searchPath).ConfigureAwait(true);
        (await database.BusinessSchemaAsync().ConfigureAwait(true)).ShouldBe(database.Owner);
        (await database.HistoryTableAsync().ConfigureAwait(true)).ShouldNotBeNullOrEmpty();
        (await database.HistoryTableAsync(database.Schema).ConfigureAwait(true)).ShouldBeNull();
        (await database.RowsAsync(database.Schema).ConfigureAwait(true)).ShouldBe(rows);
        await AssertNoOpAsync(database, searchPath: searchPath).ConfigureAwait(true);
        (await database.RowsAsync(database.Schema).ConfigureAwait(true)).ShouldBe(rows);
    }

    /// <summary>Cancels a migration waiting on its owner lock without DDL or a leaked PostgreSQL session.</summary>
    /// <param name="orders">Whether to use Orders instead of Licensing.</param>
    /// <returns>The verification task.</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InProcessCancellationInterruptsAnAdvisoryLockWait(bool orders)
    {
        const string application = "migration-in-process";
        using var deadline = Deadline();
        var database = await CreateAsync(orders, schema: null, deadline.Token).ConfigureAwait(true);
        await using var lifetime = database.ConfigureAwait(true);
        var before = await database.SnapshotAsync().ConfigureAwait(true);
        var owner = await database.OpenAsync().ConfigureAwait(true);
        await using (owner.ConfigureAwait(true))
        {
            await HoldOwnerLockAsync(owner, database.Owner, deadline.Token).ConfigureAwait(true);
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            var migration = Record.ExceptionAsync(() => database.MigrateInProcessAsync(application, cancellation.Token)).AsTask();
            int pid;
            Task signal;
            try
            {
                pid = await database.WaitForInProcessOwnerAsync(owner.ProcessID, application).ConfigureAwait(true);
            }
            finally
            {
                signal = cancellation.CancelAsync();
            }

            await Task.WhenAll(signal, migration).WaitAsync(TimeSpan.FromSeconds(5), deadline.Token).ConfigureAwait(true);
            _ = (await migration.ConfigureAwait(true)).ShouldBeAssignableTo<OperationCanceledException>();
            await database.WaitForMigrationDisconnectAsync(pid).ConfigureAwait(true);
            (await database.SnapshotAsync().ConfigureAwait(true)).ShouldBe(before);
            (await database.BusinessSchemaAsync().ConfigureAwait(true)).ShouldBeNull();
            (await database.HistoryTableAsync().ConfigureAwait(true)).ShouldBeNull();
            (await database.CatalogAsync(database.Schema).ConfigureAwait(true)).ShouldBeNull();
        }

        await database.MigrateInProcessAsync(application, deadline.Token).ConfigureAwait(true);
        await database.AssertCurrentAsync().ConfigureAwait(true);
    }

#pragma warning disable CA2100, MA0051 // The predecessor migration proof uses fixed fixture SQL and ordered boundary assertions.
    /// <summary>The additive family migration preserves prior rows, old-writer compatibility and exact history.</summary>
    /// <returns>The predecessor-schema migration proof task.</returns>
    [Fact]
    public async Task OrdersProductFamilyMigrationPreservesPriorRowsAndHistory()
    {
        using var deadline = Deadline();
        var database = await CreateAsync(orders: true, schema: null, deadline.Token).ConfigureAwait(true);
        await using var lifetime = database.ConfigureAwait(true);
        var preUpgradeOrder = new Guid(0x11111111, 0x1111, 0x4111, 0x81, 0x11, 0x11, 0x11, 0x11, 0x11, 0x11, 0x11);
        var capturedOrder = new Guid(0x22222222, 0x2222, 0x4222, 0x82, 0x22, 0x22, 0x22, 0x22, 0x22, 0x22, 0x22);
        var oldWriterOrder = new Guid(0x33333333, 0x3333, 0x4333, 0x83, 0x33, 0x33, 0x33, 0x33, 0x33, 0x33, 0x33);

        // Seed the real predecessor business schema and preserve a pre-existing messaging entry.
        await database.SeedLegacyOrdersAsync(OrdersAlignmentMigration).ConfigureAwait(true);
        await database.ExecuteAsync(sql =>
        {
            sql.CommandText =
                "INSERT INTO public.\"__EFMigrationsHistory\" (\"MigrationId\", \"ProductVersion\") VALUES ($1, $2)";
            _ = sql.Parameters.AddWithValue(LegacyCompatibilityEntry);
            _ = sql.Parameters.AddWithValue(LegacyCompatibilityVersion);
        }).ConfigureAwait(true);
        var priorHistory = (await database.HistoryAsync().ConfigureAwait(true)).ShouldNotBeNull();
        priorHistory.ShouldNotContain(OrdersFamilyMigration);
        var businessBefore = await database.BusinessRowsAsync().ConfigureAwait(true);
        (await InsertOldOrderAsync(
            database,
            preUpgradeOrder,
            CommerceTestConfiguration.SharedOfferId,
            tier: 1,
            totalAmountMinor: 1_000,
            createdAt: "2026-01-15T12:00:00Z",
            providerKey: "checkout-11111111",
            deadline.Token).ConfigureAwait(true)).ShouldBe(1);
        await database.SeedLegacyMessagingAsync().ConfigureAwait(true);
        var purchaseBefore = (await PurchaseFactsAsync(database, preUpgradeOrder, deadline.Token).ConfigureAwait(true)).ShouldNotBeNull();
        var purchaseObject = JsonNode.Parse(purchaseBefore)!.AsObject();
        purchaseObject["TenantId"]!.GetValue<string>().ShouldBe(MigrationTenant);
        purchaseObject["SubjectId"]!.GetValue<string>().ShouldBe(MigrationSubject);
        purchaseObject["OfferId"]!.GetValue<string>().ShouldBe(CommerceTestConfiguration.SharedOfferId);
        purchaseObject["Tier"]!.GetValue<int>().ShouldBe(1);
        purchaseObject["TotalAmountMinor"]!.GetValue<long>().ShouldBe(1_000L);
        purchaseObject["Currency"]!.GetValue<string>().ShouldBe("USD");
        purchaseObject["ProviderIdempotencyKey"]!.GetValue<string>().ShouldBe("checkout-11111111");
        var catalogSnapshot = purchaseObject["CatalogPriceSnapshot"]!.GetValue<string>();
        catalogSnapshot.ShouldNotBe("{}", StringComparer.Ordinal);
        PriceSnapshot.DecodeCatalog(catalogSnapshot).ShouldNotBeNull().CatalogKey.ShouldBe(CommerceTestConfiguration.SharedOfferId);
        var verifiedSnapshot = purchaseObject["VerifiedPriceSnapshot"]!.GetValue<string>();
        PriceSnapshot.Decode(verifiedSnapshot).ShouldHaveSingleItem().Code.ShouldBe(CommerceTestConfiguration.SharedOfferId);

        var queuedBefore = (await database.RowsAsync(database.Schema).ConfigureAwait(true)).ShouldNotBeNull();
        await database.MigrateAsync(searchPath: "public,orders").ConfigureAwait(true);
        var expectedHistory = string.Join(
            ',',
            priorHistory.Split(',')
                .Append(OrdersFamilyMigration + ":" + ProductInfo.GetVersion())
                .Append(StaffGrantMigration + ":" + ProductInfo.GetVersion())
                .Order(StringComparer.Ordinal));
        (await database.HistoryAsync().ConfigureAwait(true)).ShouldBe(expectedHistory);
        (await HistoryTableCountAsync(database, deadline.Token).ConfigureAwait(true)).ShouldBe("1");
        (await database.BusinessRowsAsync().ConfigureAwait(true)).ShouldBe(businessBefore);
        (await Db.TextAsync(
            database.ConnectionString,
            "SELECT \"ProductVersion\" FROM public.\"__EFMigrationsHistory\" WHERE \"MigrationId\" = $1",
            deadline.Token,
            LegacyCompatibilityEntry).ConfigureAwait(true)).ShouldBe(LegacyCompatibilityVersion);
        (await database.HistoryAsync().ConfigureAwait(true)).ShouldNotBeNull()
            .Split(',').Count(row => row.StartsWith(LegacyCompatibilityEntry + ":", StringComparison.Ordinal)).ShouldBe(1);

        var migrated = JsonNode.Parse((await database.OrderRowsAsync().ConfigureAwait(true)).ShouldNotBeNull())!.AsArray();
        migrated.Count.ShouldBe(1);
        migrated[0]!["id"]!.GetValue<string>().ShouldBe(preUpgradeOrder.ToString("D"));
        migrated[0]!["offerId"]!.GetValue<string>().ShouldBe(CommerceTestConfiguration.SharedOfferId);
        migrated[0]!["productFamilyId"].ShouldBeNull();
        (await PurchaseFactsAsync(database, preUpgradeOrder, deadline.Token).ConfigureAwait(true)).ShouldBe(purchaseBefore);
        (await database.RowsAsync(database.Schema).ConfigureAwait(true)).ShouldBe(queuedBefore);

        // A rolling old writer still inserts after the additive migration; the real read model resolves it only with fixture provenance.
        (await InsertOldOrderAsync(
            database,
            oldWriterOrder,
            CommerceTestConfiguration.SharedOfferId,
            tier: 1,
            totalAmountMinor: 1_000,
            createdAt: "2026-01-15T12:00:00Z",
            providerKey: "checkout-33333333",
            deadline.Token).ConfigureAwait(true)).ShouldBe(1);
        var unknown = await ReadCustomerOrderAsync(database, oldWriterOrder, includeProvenance: false, deadline.Token).ConfigureAwait(true);
        unknown.ProductFamilyId.ShouldBeNull();
        unknown.OfferId.ShouldBe(CommerceTestConfiguration.SharedOfferId);
        unknown.Tier.ShouldBe(Tier.Shared);
        unknown.Total.AmountMinor.ShouldBe(1_000L);
        var proven = await ReadCustomerOrderAsync(database, oldWriterOrder, includeProvenance: true, deadline.Token).ConfigureAwait(true);
        proven.ProductFamilyId.ShouldBe(CommerceTestConfiguration.FixtureProductFamilyId);
        AssertSamePurchaseFacts(proven, unknown);
        var rollingRows = JsonNode.Parse((await database.OrderRowsAsync().ConfigureAwait(true)).ShouldNotBeNull())!.AsArray();
        rollingRows.Single(row => string.Equals(row!["id"]!.GetValue<string>(), oldWriterOrder.ToString("D"), StringComparison.Ordinal))!["productFamilyId"].ShouldBeNull();

        // A new-writer captured family survives an old-writer update guarded by tenant, revision and operation fences.
        (await InsertOldOrderAsync(
            database,
            capturedOrder,
            CommerceTestConfiguration.DedicatedOfferId,
            tier: 2,
            totalAmountMinor: 3_000,
            createdAt: "2026-01-16T12:00:00Z",
            providerKey: "checkout-22222222",
            deadline.Token).ConfigureAwait(true)).ShouldBe(1);
        (await Db.ExecuteAsync(
            database.ConnectionString,
            CaptureOrderFamily,
            deadline.Token,
            CommerceTestConfiguration.FixtureProductFamilyId,
            capturedOrder).ConfigureAwait(true)).ShouldBe(1);
        var updatedAt = DateTimeOffset.Parse("2026-02-02T00:00:00Z", CultureInfo.InvariantCulture);
        (await Db.ExecuteAsync(
            database.ConnectionString,
            OldOrderUpdate,
            deadline.Token,
            capturedOrder,
            updatedAt,
            updatedAt).ConfigureAwait(true)).ShouldBe(1);
        var rows = JsonNode.Parse((await database.OrderRowsAsync().ConfigureAwait(true)).ShouldNotBeNull())!.AsArray();
        rows.Count.ShouldBe(3);
        var captured = rows.Single(row => string.Equals(row!["id"]!.GetValue<string>(), capturedOrder.ToString("D"), StringComparison.Ordinal))!;
        captured["productFamilyId"]!.GetValue<string>().ShouldBe(CommerceTestConfiguration.FixtureProductFamilyId);
        captured["approvalStatus"]!.GetValue<int>().ShouldBe(1);
        captured["approvalActorId"]!.GetValue<string>().ShouldBe("old-writer");
        captured["approvalReason"]!.GetValue<string>().ShouldBe("old-shape-update");
        captured["revision"]!.GetValue<long>().ShouldBe(2L);
        var capturedRead = await ReadCustomerOrderAsync(database, capturedOrder, includeProvenance: true, deadline.Token).ConfigureAwait(true);
        capturedRead.ProductFamilyId.ShouldBe(CommerceTestConfiguration.FixtureProductFamilyId);

        var snapshot = await database.SnapshotAsync().ConfigureAwait(true);
        var catalog = await database.CatalogAsync(database.Schema).ConfigureAwait(true);
        var orderRows = await database.OrderRowsAsync().ConfigureAwait(true);
        var business = await database.BusinessRowsAsync().ConfigureAwait(true);
        await database.MigrateAsync(searchPath: "public,orders").ConfigureAwait(true);
        (await database.HistoryAsync().ConfigureAwait(true)).ShouldBe(expectedHistory);
        (await database.SnapshotAsync().ConfigureAwait(true)).ShouldBe(snapshot);
        (await database.CatalogAsync(database.Schema).ConfigureAwait(true)).ShouldBe(catalog);
        (await database.OrderRowsAsync().ConfigureAwait(true)).ShouldBe(orderRows);
        (await database.BusinessRowsAsync().ConfigureAwait(true)).ShouldBe(business);
        (await database.RowsAsync(database.Schema).ConfigureAwait(true)).ShouldBe(queuedBefore);
        (await PurchaseFactsAsync(database, preUpgradeOrder, deadline.Token).ConfigureAwait(true)).ShouldBe(purchaseBefore);
        (await HistoryTableCountAsync(database, deadline.Token).ConfigureAwait(true)).ShouldBe("1");
    }
#pragma warning restore CA2100, MA0051

    /// <summary>Wolverine restores its own missing storage on the explicit migration path.</summary>
    /// <param name="orders">Whether to use Orders instead of Licensing.</param>
    /// <returns>The verification task.</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WolverineRepairsMissingStorage(bool orders)
    {
        using var deadline = Deadline();
        var database = await CreateAsync(orders, schema: null, deadline.Token).ConfigureAwait(true);
        await using var lifetime = database.ConfigureAwait(true);
        var unrelated = await database.CatalogAsync("reference").ConfigureAwait(true);
        await database.MigrateAsync().ConfigureAwait(true);
        var history = await database.HistoryAsync().ConfigureAwait(true);
        var original = await database.CatalogAsync(database.Schema).ConfigureAwait(true);
        original.ShouldNotBeNull().ShouldContain("wolverine_dead_letters");
        await database.ExecuteAsync(static sql => sql.CommandText = "DROP TABLE wolverine_dead_letters").ConfigureAwait(true);
        (await database.CatalogAsync(database.Schema).ConfigureAwait(true)).ShouldNotBe(original, StringComparer.Ordinal);
        await database.MigrateAsync().ConfigureAwait(true);
        (await database.CatalogAsync(database.Schema).ConfigureAwait(true)).ShouldBe(original);
        await AssertNoOpAsync(database).ConfigureAwait(true);
        (await database.HistoryAsync().ConfigureAwait(true)).ShouldBe(history);
        (await database.CatalogAsync("reference").ConfigureAwait(true)).ShouldBe(unrelated);
    }

    /// <summary>Interrupts Wolverine storage setup and retries without losing durable messages.</summary>
    /// <param name="orders">Whether to use Orders instead of Licensing.</param>
    /// <returns>The verification task.</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InterruptedExpansionRollsBackAndCanBeRetried(bool orders)
    {
        using var deadline = Deadline();
        var database = await CreateAsync(orders, schema: null, deadline.Token).ConfigureAwait(true);
        await using var lifetime = database.ConfigureAwait(true);
        await database.SeedPriorAsync().ConfigureAwait(true);
        var prior = await database.CatalogAsync(database.Schema).ConfigureAwait(true);
        var snapshot = await database.SnapshotAsync().ConfigureAwait(true);
        var unrelated = await database.CatalogAsync("reference").ConfigureAwait(true);
        var history = await database.HistoryAsync().ConfigureAwait(true);
        var rows = await database.RowsAsync(database.Schema).ConfigureAwait(true);
        var barrier = await BlockAsync(database, deadline.Token).ConfigureAwait(true);
        await using (barrier.ConfigureAwait(true))
        {
            // Bound any Wolverine retry while the deliberate table lock is held.
            using var process = database.Start("migration-first", schema: null, configure: info =>
            {
                var key = orders ? "ConnectionStrings__orders" : "ConnectionStrings__LicensingWrite";
                info.Environment[key] = new NpgsqlConnectionStringBuilder(info.Environment[key])
                {
                    Options = "-c lock_timeout=4000",
                }.ConnectionString;
            });
            var pid = await database.WaitForLockAsync().ConfigureAwait(true);
            await database.ExecuteAsync(sql =>
            {
                sql.CommandText = "SELECT pg_cancel_backend($1)";
                _ = sql.Parameters.AddWithValue(pid);
            }).ConfigureAwait(true);
            await process.ExpectExitAsync("57014", deadline.Token).ConfigureAwait(true);
            (await database.CatalogAsync(database.Schema).ConfigureAwait(true)).ShouldBe(prior);
            (await database.HistoryAsync().ConfigureAwait(true)).ShouldBe(history);
            (await database.SnapshotAsync().ConfigureAwait(true)).ShouldBe(snapshot);
            (await database.RowsAsync(database.Schema).ConfigureAwait(true)).ShouldBe(rows);
        }

        await database.MigrateAsync().ConfigureAwait(true);
        await AssertNoOpAsync(database).ConfigureAwait(true);
        (await database.RowsAsync(database.Schema).ConfigureAwait(true)).ShouldBe(rows);
        (await database.HistoryAsync().ConfigureAwait(true)).ShouldBe(history);
        (await database.CatalogAsync("reference").ConfigureAwait(true)).ShouldBe(unrelated);
    }

    /// <summary>Independent processes contend on the owner lock even for two different eligible Orders schemas.</summary>
    /// <param name="orders">Whether to use Orders instead of Licensing.</param>
    /// <param name="differentTargets">Whether the second process requests the other eligible schema.</param>
    /// <returns>The verification task.</returns>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task ConcurrentProcessesSerializeBeforeCatalogPreflight(bool orders, bool differentTargets)
    {
        using var deadline = Deadline();
        var schema = differentTargets ? Custom : null;
        var database = await CreateAsync(orders, schema, deadline.Token).ConfigureAwait(true);
        await using var lifetime = database.ConfigureAwait(true);
        await database.SeedPriorAsync().ConfigureAwait(true);
        var rows = await database.RowsAsync(database.Schema).ConfigureAwait(true);
        var history = await database.HistoryAsync().ConfigureAwait(true);
        var unrelated = await database.CatalogAsync("reference").ConfigureAwait(true);
        var barrier = await BlockAsync(database, deadline.Token).ConfigureAwait(true);
        await using var blocker = barrier.ConfigureAwait(true);
        var owner = await database.OpenAsync().ConfigureAwait(true);
        await using var ownerLifetime = owner.ConfigureAwait(true);
        await HoldOwnerLockAsync(owner, database.Owner, deadline.Token).ConfigureAwait(true);
        using var first = database.Start("migration-first", schema);
        await database.WaitForOwnersAsync(owner.ProcessID, 1).ConfigureAwait(true);
        using var second = database.Start("migration-second", schema: null);
        await database.WaitForOwnersAsync(owner.ProcessID, 2).ConfigureAwait(true);
        await owner.CloseAsync().ConfigureAwait(true);
        _ = await database.WaitForLockAsync().ConfigureAwait(true);
        await barrier.CloseAsync().ConfigureAwait(true);
        await first.ExpectExitAsync(rejection: null, deadline.Token).ConfigureAwait(true);
        await second.ExpectExitAsync(differentTargets ? Rejected : null, deadline.Token).ConfigureAwait(true);
        (await database.CatalogAsync("reference").ConfigureAwait(true)).ShouldBe(unrelated);
        await AssertNoOpAsync(database).ConfigureAwait(true);
        (await database.HistoryAsync().ConfigureAwait(true)).ShouldBe(history);
        (await database.RowsAsync(database.Schema).ConfigureAwait(true)).ShouldBe(rows);
        if (differentTargets)
        {
            (await database.CatalogAsync("orders_messaging").ConfigureAwait(true)).ShouldBeNull();
        }
    }

    private static Task<int> InsertOldOrderAsync(
        CommerceMigrationDatabase database,
        Guid orderId,
        string offerId,
        int tier,
        long totalAmountMinor,
        string createdAt,
        string providerKey,
        CancellationToken cancellationToken)
    {
        var tierName = tier == (int)Tier.Dedicated ? "dedicated" : "shared";
        var catalogSnapshot = PriceSnapshot.EncodeCatalog(new BillingPrice(
            offerId,
            tierName,
            [new BillingPriceLine(offerId, totalAmountMinor, "USD", "month", 1)]));
        var verifiedSnapshot = PriceSnapshot.Encode(
            [new BillingVerifiedPriceLine(offerId, providerKey, totalAmountMinor, "USD", "month", 1)]);
        return Db.ExecuteAsync(
            database.ConnectionString,
            OldOrderInsert,
            cancellationToken,
            orderId,
            DateTimeOffset.Parse(createdAt, CultureInfo.InvariantCulture),
            tier,
            offerId,
            providerKey,
            orderId.ToString("D"),
            MigrationSubject,
            Guid.NewGuid(),
            MigrationTenant,
            totalAmountMinor,
            catalogSnapshot,
            verifiedSnapshot);
    }

    private static Task<string?> PurchaseFactsAsync(
        CommerceMigrationDatabase database,
        Guid orderId,
        CancellationToken cancellationToken) =>
        Db.TextAsync(
            database.ConnectionString,
            "SELECT (to_jsonb(o) - 'ProductFamilyId')::text FROM orders.\"Orders\" o WHERE o.\"Id\" = $1",
            cancellationToken,
            orderId);

    private static Task<string?> HistoryTableCountAsync(CommerceMigrationDatabase database, CancellationToken cancellationToken) =>
        Db.TextAsync(
            database.ConnectionString,
            "SELECT count(*)::text FROM pg_class WHERE relname = '__EFMigrationsHistory' AND relkind IN ('r', 'p')",
            cancellationToken);

    private static async Task<CustomerOrderDto> ReadCustomerOrderAsync(
        CommerceMigrationDatabase database,
        Guid orderId,
        bool includeProvenance,
        CancellationToken cancellationToken)
    {
        var operation = new OperationContext();
        operation.Initialize(DataScope.ForTenant(MigrationTenant));
        var options = new DbContextOptionsBuilder<OrdersReadDbContext>()
            .UseNpgsql(database.ConnectionString)
            .Options;
        var context = new OrdersReadDbContext(options, operation);
        await using var contextLifetime = context.ConfigureAwait(false);
        var repository = new GenericReadRepository<OrderReadModel, Guid, OrdersReadDbContext>(context);
        var history = new OrderProductFamilyHistory(Options.Create(HistoryOptions(includeProvenance)));
        var result = await GetCustomerOrderHandler.HandleAsync(
            new GetCustomerOrderQuery(MigrationTenant, MigrationSubject, orderId),
            repository,
            history,
            TimeProvider.System,
            cancellationToken).ConfigureAwait(false);
        result.IsError.ShouldBeFalse();
        return result.Value;
    }

    private static OrderProductFamilyHistoryOptions HistoryOptions(bool includeProvenance)
    {
        var options = new OrderProductFamilyHistoryOptions();
        if (!includeProvenance)
        {
            return options;
        }

        options.Version = CommerceTestConfiguration.FixtureFamilyMapVersion;
        options.Entries.Add(HistoryEntry(CommerceTestConfiguration.SharedOfferId, Tier.Shared));
        options.Entries.Add(HistoryEntry(CommerceTestConfiguration.DedicatedOfferId, Tier.Dedicated));
        return options;
    }

    private static OrderProductFamilyHistoryEntryOptions HistoryEntry(string offerId, Tier tier) =>
        new()
        {
            OfferId = offerId,
            Tier = tier,
            ProductFamilyId = CommerceTestConfiguration.FixtureProductFamilyId,
            EffectiveFrom = DateTimeOffset.Parse(CommerceTestConfiguration.FixtureFamilyEffectiveFrom, CultureInfo.InvariantCulture),
            EffectiveTo = DateTimeOffset.Parse(CommerceTestConfiguration.FixtureFamilyEffectiveTo, CultureInfo.InvariantCulture),
            Source = CommerceTestConfiguration.FixtureFamilySource,
        };

    private static void AssertSamePurchaseFacts(CustomerOrderDto left, CustomerOrderDto right)
    {
        left.OrderId.ShouldBe(right.OrderId);
        left.SubscriptionId.ShouldBe(right.SubscriptionId);
        left.OfferId.ShouldBe(right.OfferId);
        left.Tier.ShouldBe(right.Tier);
        left.AddOnCodes.SequenceEqual(right.AddOnCodes, StringComparer.Ordinal).ShouldBeTrue();
        left.Total.ShouldBe(right.Total);
        left.Status.ShouldBe(right.Status);
        left.Revision.ShouldBe(right.Revision);
        left.CreatedAt.ShouldBe(right.CreatedAt);
        left.UpdatedAt.ShouldBe(right.UpdatedAt);
        left.DesiredRevision.ShouldBe(right.DesiredRevision);
    }

    private static Task WriteSchemaSettingAsync(string root, string file, string schema, CancellationToken token) =>
        File.WriteAllTextAsync(Path.Combine(root, file), $$"""{"CommerceOrders":{"MessagingSchema":"{{schema}}"} }""", token);

    private static void ConfigureProcessSettings(ProcessStartInfo info, string source, string workingDirectory, string aspnetRoot, string dotnetRoot, string cliRoot)
    {
        info.WorkingDirectory = workingDirectory;
        var environment = info.Environment;
        _ = environment.Remove("ASPNETCORE_CONTENTROOT");
        _ = environment.Remove("ASPNETCORE_ENVIRONMENT");
        _ = environment.Remove("DOTNET_CONTENTROOT");
        _ = environment.Remove("DOTNET_ENVIRONMENT");
        if (!string.Equals(source, "base", StringComparison.Ordinal))
        {
            environment["ASPNETCORE_CONTENTROOT"] = aspnetRoot;
            environment["ASPNETCORE_ENVIRONMENT"] = "AspNet";
        }

        var hasCliSchema = string.Equals(source, "command-line", StringComparison.Ordinal);
        var hasEnvSchema = hasCliSchema || string.Equals(source, "environment", StringComparison.Ordinal);
        var hasCliBootstrap = hasEnvSchema || string.Equals(source, "bootstrap", StringComparison.Ordinal);
        if (hasCliBootstrap || string.Equals(source, "dotnet", StringComparison.Ordinal))
        {
            environment["DOTNET_CONTENTROOT"] = dotnetRoot;
            environment["DOTNET_ENVIRONMENT"] = "DotNet";
        }

        if (hasCliBootstrap)
        {
            info.ArgumentList.Add("--contentRoot=" + cliRoot);
            info.ArgumentList.Add("--environment=CommandLine");
        }

        if (hasEnvSchema)
        {
            environment["CommerceOrders__MessagingSchema"] = "orders_from_environment";
        }

        if (hasCliSchema)
        {
            info.ArgumentList.Add("--CommerceOrders:MessagingSchema=orders_from_command_line");
        }
    }

    private static async Task HoldOwnerLockAsync(NpgsqlConnection connection, string owner, CancellationToken token)
    {
        var command = connection.CreateCommand();
        await using var lifetime = command.ConfigureAwait(true);
        command.CommandText = "SELECT pg_advisory_lock(hashtextextended('teck.cloud.messaging-migration:' || $1 || ':' || current_database(), 0))";
        _ = command.Parameters.AddWithValue(owner);
        _ = await command.ExecuteNonQueryAsync(token).ConfigureAwait(true);
    }

    private static CancellationTokenSource Deadline()
    {
        var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(90));
        return deadline;
    }

    private static async Task<NpgsqlConnection> BlockAsync(CommerceMigrationDatabase database, CancellationToken token)
    {
        var connection = await database.OpenAsync().ConfigureAwait(true);
        var command = connection.CreateCommand();
        await using var lifetime = command.ConfigureAwait(true);
        command.CommandText = "BEGIN; LOCK TABLE wolverine_dead_letters IN ACCESS SHARE MODE";
        _ = await command.ExecuteNonQueryAsync(token).ConfigureAwait(true);
        return connection;
    }

    private static async Task AssertStaffGrantSchemaAsync(CommerceMigrationDatabase database)
    {
        (await database.ScalarTextAsync(static sql => sql.CommandText = "SELECT count(*)::text FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace WHERE n.nspname = 'orders_authorization' AND p.proname IN ('grant_staff_permission', 'revoke_staff_permission', 'revoke_staff_subject')").ConfigureAwait(true)).ShouldBe("3");
        (await database.ScalarTextAsync(static sql => sql.CommandText = "SELECT has_schema_privilege('orders_user', 'orders_authorization', 'USAGE')::text").ConfigureAwait(true)).ShouldBe("true");
        (await database.ScalarTextAsync(static sql => sql.CommandText = "SELECT has_table_privilege('orders_user', 'orders_authorization.\"StaffGrants\"', 'SELECT')::text").ConfigureAwait(true)).ShouldBe("true");
        (await database.ScalarTextAsync(static sql => sql.CommandText = "SELECT has_table_privilege('orders_user', 'orders_authorization.\"StaffGrants\"', 'INSERT,UPDATE,DELETE')::text").ConfigureAwait(true)).ShouldBe("false");
        (await database.ScalarTextAsync(static sql => sql.CommandText = "SELECT has_table_privilege('orders_user', 'orders_authorization.\"StaffGrantAudit\"', 'SELECT,INSERT,UPDATE,DELETE')::text").ConfigureAwait(true)).ShouldBe("false");
    }

    private static async Task AssertNoOpAsync(CommerceMigrationDatabase database, string historySchema = "public", string? searchPath = null)
    {
        await database.AssertCurrentAsync(historySchema).ConfigureAwait(true);
        var history = await database.HistoryAsync(historySchema).ConfigureAwait(true);
        var snapshot = await database.SnapshotAsync().ConfigureAwait(true);
        await database.MigrateAsync(searchPath: searchPath).ConfigureAwait(true);
        await database.AssertCurrentAsync(historySchema).ConfigureAwait(true);
        (await database.SnapshotAsync().ConfigureAwait(true)).ShouldBe(snapshot);
        (await database.HistoryAsync(historySchema).ConfigureAwait(true)).ShouldBe(history);
    }

    private static async Task<string> WaitForTextAsync(
        string connectionString,
        string sql,
        CancellationToken cancellationToken)
    {
        string? text = null;
        await BoundedWait.UntilAsync(
            async token =>
            {
                try
                {
                    text = await Db.TextAsync(connectionString, sql, token).ConfigureAwait(true);
                    return text is not null;
                }
                catch (NpgsqlException)
                {
                    return false;
                }
            },
            TimeSpan.FromSeconds(60),
            "physical standby did not accept reads",
            cancellationToken).ConfigureAwait(true);
        return text!;
    }

    private async Task<CommerceMigrationDatabase> CreateAsync(bool orders, string? schema, CancellationToken token)
    {
        var database = new CommerceMigrationDatabase(orders ? postgres.Orders : postgres.Licensing, orders, schema, token);
        await database.CreateAsync().ConfigureAwait(true);
        return database;
    }
}
