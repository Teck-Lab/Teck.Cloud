using System.Diagnostics;
using System.Text.Json.Nodes;
using Commerce.IntegrationTests.Infrastructure;
using Npgsql;
using Shouldly;
using Xunit;

namespace Commerce.IntegrationTests.Tests;

/// <summary>Exercises the two migration executables against isolated, existing PostgreSQL primaries.</summary>
/// <param name="postgres">Class-owned real PostgreSQL servers.</param>
public sealed class CommerceMessagingSchemaMigrationTests(CommercePostgresFixture postgres) : IClassFixture<CommercePostgresFixture>
{
    private const string Custom = "regional_orders";
    private const string Rejected = "messaging catalog";
    private const string OrdersBusinessMigration = "20261209030000_RestoreProvableNoDispatchCheckout";
    private const string PriorOrderColumns =
        "\"Id\", \"CreatedAt\", \"IsDeleted\", \"TenantId\", \"SubjectId\", \"SubscriptionId\", \"OfferId\", \"Tier\", " +
        "\"AddOnCodesCsv\", \"TotalAmountMinor\", \"Currency\", \"Revision\", \"SortKey\", \"CheckoutRequestedAt\", " +
        "\"CheckoutCreateAttempts\", \"CatalogPriceSnapshot\", \"ProviderIdempotencyKey\", \"PaymentStatus\", " +
        "\"EvidenceRevision\", \"FulfillmentStatus\", \"ProofEvidenceRevision\", \"DesiredRevision\", " +
        "\"DesiredEnabled\", \"DesiredTier\", \"DesiredAddOnCodesCsv\", \"LicenseState\", \"AppliedDesiredRevision\", " +
        "\"ApprovalStatus\"";

    private const string PriorOrderInsertFirst =
        "INSERT INTO orders.\"Orders\" (" + PriorOrderColumns + ") VALUES " +
        "('11111111-1111-4111-8111-111111111111', '2026-01-15T12:00:00Z', false, 'migration-tenant', " +
        "'migration-subject', 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa', 'postgres-shared-monthly', 1, " +
        "'', 1000, 'USD', 1, '11111111-1111-4111-8111-111111111111', '2026-01-15T12:00:00Z', 0, " +
        "'{}', 'checkout-11111111', 0, 0, 0, 0, 0, false, 1, '', 0, 0, 0);";

    private const string PriorOrderInsertSecond =
        "INSERT INTO orders.\"Orders\" (" + PriorOrderColumns + ") VALUES " +
        "('22222222-2222-4222-8222-222222222222', '2026-01-16T12:00:00Z', false, 'migration-tenant', " +
        "'migration-subject', 'bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb', 'postgres-dedicated-monthly', 2, " +
        "'', 3000, 'USD', 1, '22222222-2222-4222-8222-222222222222', '2026-01-16T12:00:00Z', 0, " +
        "'{}', 'checkout-22222222', 0, 0, 0, 0, 0, false, 2, '', 0, 0, 0);";

    private const string PriorOrderInsertThird =
        "INSERT INTO orders.\"Orders\" (" + PriorOrderColumns + ") VALUES " +
        "('33333333-3333-4333-8333-333333333333', '2026-01-17T12:00:00Z', false, 'migration-tenant', " +
        "'migration-subject', 'cccccccc-cccc-4ccc-8ccc-cccccccccccc', 'postgres-shared-monthly', 1, " +
        "'', 1000, 'USD', 1, '33333333-3333-4333-8333-333333333333', '2026-01-17T12:00:00Z', 0, " +
        "'{}', 'checkout-33333333', 0, 0, 0, 0, 0, false, 1, '', 0, 0, 0);";

    private const string PriorOrderUpdate =
        "UPDATE orders.\"Orders\" " +
        "SET \"UpdatedOn\"='2026-02-02T00:00:00Z', \"UpdatedBy\"='old-writer', \"Revision\"=2, " +
        "\"ApprovalStatus\"=1, \"ApprovalActorId\"='old-writer', \"ApprovalReason\"='old-shape-update', " +
        "\"ApprovalOccurredAt\"='2026-02-02T00:00:00Z' " +
        "WHERE \"Id\"='22222222-2222-4222-8222-222222222222';";

    /// <summary>Fresh stores exactly match the frozen catalog and stay bound across reruns.</summary>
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

        var history = await database.HistoryAsync().ConfigureAwait(true);
        await database.ExecuteAsync(static sql => sql.CommandText = "COMMENT ON COLUMN wolverine_incoming_envelopes.group_id IS 'wrong-owner'").ConfigureAwait(true);
        await database.MigrateAsync(Rejected).ConfigureAwait(true);
        (await database.MarkerAsync(database.Schema).ConfigureAwait(true)).ShouldBe("wrong-owner");
        (await database.HistoryAsync().ConfigureAwait(true)).ShouldBe(history);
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
        (await database.HistoryTableAsync().ConfigureAwait(true)).ShouldBeNull();
        (await database.BusinessSchemaAsync().ConfigureAwait(true)).ShouldBeNull();
        (await database.CatalogAsync(database.Schema).ConfigureAwait(true)).ShouldBeNull();
        (await database.MarkerAsync(database.Schema).ConfigureAwait(true)).ShouldBeNull();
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
        (await database.HistoryAsync(database.Owner).ConfigureAwait(true)).ShouldBe(history + "," + database.HistoryEntry);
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
        (await database.MarkerAsync(database.Schema).ConfigureAwait(true)).ShouldBeNull();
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

    /// <summary>A swapped primary rejects the other service even when only its messaging marker identifies the owner.</summary>
    /// <param name="orders">Whether Orders owns the populated primary.</param>
    /// <param name="current">Whether the populated store has already expanded.</param>
    /// <param name="markerOnly">Whether to remove EF history before launching the other service.</param>
    /// <returns>The verification task.</returns>
    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, true)]
    [InlineData(false, true, true)]
    public async Task SwappedPrimaryRejectsBeforeWrites(bool orders, bool current, bool markerOnly)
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

        if (markerOnly)
        {
            await database.ExecuteAsync(static sql => sql.CommandText = "DROP TABLE public.\"__EFMigrationsHistory\"").ConfigureAwait(true);
        }

        var requester = orders ? "licensing" : "orders";
        var target = orders ? "licensing_messages" : "orders_messaging";
        var initial = orders ? "20261127000000_InitialOrders" : "20261127120000_InitialLicensing";
        var snapshot = await database.SnapshotAsync().ConfigureAwait(true);
        var catalog = await database.CatalogAsync(database.Schema).ConfigureAwait(true);
        catalog.ShouldNotBeNullOrEmpty();
        var marker = await database.MarkerAsync(database.Schema).ConfigureAwait(true);
        marker.ShouldBe(current ? $"teck.cloud.messaging-schema:{database.Owner}:{database.MigrationId}:{database.Schema}" : null);
        var history = markerOnly ? null : await database.HistoryAsync().ConfigureAwait(true);
        var rows = await database.RowsAsync(database.Schema).ConfigureAwait(true);
        var business = await database.BusinessRowsAsync().ConfigureAwait(true);
        business.ShouldNotBeNullOrEmpty();

        using var process = database.StartSibling();
        await process.ExpectExitAsync(markerOnly ? Rejected : $"'{initial}' is not owned by service '{requester}'", deadline.Token).ConfigureAwait(true);
        (await database.SnapshotAsync().ConfigureAwait(true)).ShouldBe(snapshot);
        (await database.SchemaAsync(requester).ConfigureAwait(true)).ShouldBeNull();
        (await database.SchemaAsync(target).ConfigureAwait(true)).ShouldBeNull();
        (await database.CatalogAsync(target).ConfigureAwait(true)).ShouldBeNull();
        (await database.CatalogAsync(database.Schema).ConfigureAwait(true)).ShouldBe(catalog);
        (await database.MarkerAsync(database.Schema).ConfigureAwait(true)).ShouldBe(marker);
        (await database.RowsAsync(database.Schema).ConfigureAwait(true)).ShouldBe(rows);
        (await database.BusinessRowsAsync().ConfigureAwait(true)).ShouldBe(business);
        if (markerOnly)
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

    /// <summary>One foreign migration among owned rows invalidates an otherwise current, visible business history.</summary>
    /// <returns>The verification task.</returns>
    [Fact]
    public async Task MixedHistoryRejectsEvenOnRerun()
    {
        using var deadline = Deadline();
        var database = await CreateAsync(orders: true, schema: null, deadline.Token).ConfigureAwait(true);
        await using var lifetime = database.ConfigureAwait(true);
        await database.MigrateAsync().ConfigureAwait(true);
        await database.MoveHistoryAndSeedBusinessAsync().ConfigureAwait(true);
        await database.ExecuteAsync(static sql => sql.CommandText = "INSERT INTO orders.\"__EFMigrationsHistory\" (\"MigrationId\",\"ProductVersion\") " +
            "VALUES ('20261127120000_InitialLicensing','10.0.15')").ConfigureAwait(true);
        var history = await database.HistoryAsync(database.Owner).ConfigureAwait(true);
        var snapshot = await database.SnapshotAsync().ConfigureAwait(true);
        await database.MigrateAsync("'20261127120000_InitialLicensing' is not owned by service 'orders'", searchPath: "public,orders").ConfigureAwait(true);
        (await database.HistoryAsync(database.Owner).ConfigureAwait(true)).ShouldBe(history);
        (await database.SnapshotAsync().ConfigureAwait(true)).ShouldBe(snapshot);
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
        await database.MigrateAsync("refusing to create EF migrations history inside the messaging catalog", database.Schema + ",public").ConfigureAwait(true);
        (await database.SnapshotAsync().ConfigureAwait(true)).ShouldBe(snapshot);
        (await database.HistoryTableAsync().ConfigureAwait(true)).ShouldBeNull();
        (await database.HistoryTableAsync(database.Schema).ConfigureAwait(true)).ShouldBeNull();
        (await database.BusinessSchemaAsync().ConfigureAwait(true)).ShouldBeNull();
        (await database.CatalogAsync(database.Schema).ConfigureAwait(true)).ShouldBe(prior);
        (await database.MarkerAsync(database.Schema).ConfigureAwait(true)).ShouldBeNull();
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

#pragma warning disable CA2100, MA0051 // Every statement is a fixed fixture constant with no external input.
    /// <summary>The additive family column preserves prior Orders rows and supports old-shape inserts and updates.</summary>
    /// <returns>The prior-schema migration evidence task.</returns>
    [Fact]
    public async Task OrdersProductFamilyMigrationPreservesPriorRowsAndHistory()
    {
        using var deadline = Deadline();
        var database = await CreateAsync(orders: true, schema: null, deadline.Token).ConfigureAwait(true);
        await using var lifetime = database.ConfigureAwait(true);
        await database.SeedPriorAsync().ConfigureAwait(true);
        await database.MoveHistoryAndSeedBusinessAsync().ConfigureAwait(true);
        var fullHistory = (await database.HistoryAsync(database.Owner).ConfigureAwait(true)).ShouldNotBeNull();
        fullHistory.ShouldContain("20261216000000_AddOrderProductFamily");
        await database.ExecuteAsync(static sql => sql.CommandText =
            "ALTER TABLE orders.\"Orders\" DROP COLUMN IF EXISTS \"ProductFamilyId\"; " +
            "DELETE FROM orders.\"__EFMigrationsHistory\" WHERE \"MigrationId\"='20261216000000_AddOrderProductFamily';").ConfigureAwait(true);
        var priorHistory = (await database.HistoryAsync(database.Owner).ConfigureAwait(true)).ShouldNotBeNull();
        priorHistory.ShouldNotContain("20261216000000_AddOrderProductFamily");
        var businessBefore = await database.BusinessRowsAsync().ConfigureAwait(true);
        await database.ExecuteAsync(static sql => sql.CommandText = PriorOrderInsertFirst + PriorOrderInsertSecond).ConfigureAwait(true);

        await database.MigrateAsync(searchPath: "public,orders").ConfigureAwait(true);
        var expectedHistory = string.Join(
            ',',
            fullHistory.Split(',').Append(database.HistoryEntry).Order(StringComparer.Ordinal));
        (await database.HistoryAsync(database.Owner).ConfigureAwait(true)).ShouldBe(expectedHistory);
        (await database.BusinessRowsAsync().ConfigureAwait(true)).ShouldBe(businessBefore);
        var migratedRows = JsonNode.Parse((await database.OrderRowsAsync().ConfigureAwait(true)).ShouldNotBeNull())!.AsArray();
        migratedRows.Count.ShouldBe(2);
        foreach (var row in migratedRows)
        {
            row!["productFamilyId"].ShouldBeNull();
        }

        await database.ExecuteAsync(static sql => sql.CommandText =
            "UPDATE orders.\"Orders\" SET \"ProductFamilyId\"='postgresql' WHERE \"Id\"='22222222-2222-4222-8222-222222222222';").ConfigureAwait(true);
        await database.ExecuteAsync(static sql => sql.CommandText = PriorOrderInsertThird).ConfigureAwait(true);
        await database.ExecuteAsync(static sql => sql.CommandText = PriorOrderUpdate).ConfigureAwait(true);

        var rowsText = (await database.OrderRowsAsync().ConfigureAwait(true)).ShouldNotBeNull();
        var rows = JsonNode.Parse(rowsText)!.AsArray();
        rows.Count.ShouldBe(3);
        var historical = rows.Single(row => string.Equals(row!["id"]!.GetValue<string>(), "11111111-1111-4111-8111-111111111111", StringComparison.Ordinal))!;
        historical["productFamilyId"].ShouldBeNull();
        historical["offerId"]!.GetValue<string>().ShouldBe("postgres-shared-monthly");
        var captured = rows.Single(row => string.Equals(row!["id"]!.GetValue<string>(), "22222222-2222-4222-8222-222222222222", StringComparison.Ordinal))!;
        captured["productFamilyId"]!.GetValue<string>().ShouldBe("postgresql");
        captured["approvalReason"]!.GetValue<string>().ShouldBe("old-shape-update");
        captured["approvalActorId"]!.GetValue<string>().ShouldBe("old-writer");
        captured["revision"]!.GetValue<long>().ShouldBe(2L);
        var inserted = rows.Single(row => string.Equals(row!["id"]!.GetValue<string>(), "33333333-3333-4333-8333-333333333333", StringComparison.Ordinal))!;
        inserted["productFamilyId"].ShouldBeNull();

        var snapshot = await database.SnapshotAsync().ConfigureAwait(true);
        await database.MigrateAsync(searchPath: "public,orders").ConfigureAwait(true);
        await database.AssertCurrentAsync(database.Owner).ConfigureAwait(true);
        (await database.HistoryAsync(database.Owner).ConfigureAwait(true)).ShouldBe(expectedHistory);
        (await database.SnapshotAsync().ConfigureAwait(true)).ShouldBe(snapshot);
        (await database.OrderRowsAsync().ConfigureAwait(true)).ShouldBe(rowsText);
    }
#pragma warning restore CA2100, MA0051

    /// <summary>Unknown predecessors and expanded-but-unbound targets fail before any DDL.</summary>
    /// <param name="orders">Whether to use Orders instead of Licensing.</param>
    /// <returns>The verification task.</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DriftIsNeverRepaired(bool orders)
    {
        using var deadline = Deadline();
        var database = await CreateAsync(orders, schema: null, deadline.Token).ConfigureAwait(true);
        await using var lifetime = database.ConfigureAwait(true);
        var unrelated = await database.CatalogAsync("reference").ConfigureAwait(true);
        await database.SeedAsync(database.Schema).ConfigureAwait(true);
        await database.ExecuteAsync(static sql => sql.CommandText = "ALTER TABLE wolverine_dead_letters ALTER COLUMN message_type TYPE text").ConfigureAwait(true);
        await AssertRejectedAsync(database).ConfigureAwait(true);
        await database.ExecuteAsync(static sql => sql.CommandText = "ALTER TABLE wolverine_dead_letters ALTER COLUMN message_type TYPE varchar; DROP INDEX idx_wolverine_dead_letters_failure_group").ConfigureAwait(true);
        await AssertRejectedAsync(database).ConfigureAwait(true);
        await database.ExecuteAsync(static sql => sql.CommandText = "DO $seed$ BEGIN EXECUTE format('DROP SCHEMA %I CASCADE', current_setting('fixture.target')); EXECUTE format($ddl$ " +
            CommerceMessagingStoreSql.Current + " $ddl$, current_setting('fixture.target')); END $seed$;").ConfigureAwait(true);
        await AssertRejectedAsync(database).ConfigureAwait(true);
        (await database.CatalogAsync("reference").ConfigureAwait(true)).ShouldBe(unrelated);
    }

    /// <summary>Cancels a real blocked ALTER after the inbox lock, then retries from the exact predecessor.</summary>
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
            using var process = database.Start("migration-first", schema: null);
            var pid = await database.WaitForLockAsync(second: false).ConfigureAwait(true);
            await database.ExecuteAsync(sql =>
            {
                sql.CommandText = "SELECT pg_cancel_backend($1)";
                _ = sql.Parameters.AddWithValue(pid);
            }).ConfigureAwait(true);
            await process.ExpectExitAsync("57014", deadline.Token).ConfigureAwait(true);
            (await database.CatalogAsync(database.Schema).ConfigureAwait(true)).ShouldBe(prior);
            (await database.MarkerAsync(database.Schema).ConfigureAwait(true)).ShouldBeNull();
            (await database.HistoryAsync().ConfigureAwait(true)).ShouldBe(history);
            (await database.SnapshotAsync().ConfigureAwait(true)).ShouldBe(snapshot);
            (await database.RowsAsync(database.Schema).ConfigureAwait(true)).ShouldBe(rows);
        }

        await database.MigrateAsync().ConfigureAwait(true);
        await AssertNoOpAsync(database).ConfigureAwait(true);
        (await database.RowsAsync(database.Schema).ConfigureAwait(true)).ShouldBe(rows);
        (await database.HistoryAsync().ConfigureAwait(true)).ShouldBe(history + "," + database.HistoryEntry);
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
        string? losingCatalog = null;
        string? losingRows = null;
        if (differentTargets)
        {
            await database.SeedAsync("orders_messaging").ConfigureAwait(true);
            losingCatalog = await database.CatalogAsync("orders_messaging").ConfigureAwait(true);
            losingRows = await database.RowsAsync("orders_messaging").ConfigureAwait(true);
        }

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
        _ = await database.WaitForLockAsync(second: true).ConfigureAwait(true);
        await barrier.CloseAsync().ConfigureAwait(true);
        await first.ExpectExitAsync(rejection: null, deadline.Token).ConfigureAwait(true);
        await second.ExpectExitAsync(differentTargets ? Rejected : null, deadline.Token).ConfigureAwait(true);
        (await database.CatalogAsync("reference").ConfigureAwait(true)).ShouldBe(unrelated);
        await AssertNoOpAsync(database).ConfigureAwait(true);
        (await database.HistoryAsync().ConfigureAwait(true)).ShouldBe(history + "," + database.HistoryEntry);
        (await database.RowsAsync(database.Schema).ConfigureAwait(true)).ShouldBe(rows);
        if (differentTargets)
        {
            (await database.CatalogAsync("orders_messaging").ConfigureAwait(true)).ShouldBe(losingCatalog);
            (await database.MarkerAsync("orders_messaging").ConfigureAwait(true)).ShouldBeNull();
            (await database.RowsAsync("orders_messaging").ConfigureAwait(true)).ShouldBe(losingRows);
        }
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

    private static async Task AssertRejectedAsync(CommerceMigrationDatabase database)
    {
        var before = await database.CatalogAsync(database.Schema).ConfigureAwait(true);
        await database.MigrateAsync(Rejected).ConfigureAwait(true);
        (await database.HistoryTableAsync().ConfigureAwait(true)).ShouldBeNull();
        (await database.BusinessSchemaAsync().ConfigureAwait(true)).ShouldBeNull();
        (await database.CatalogAsync(database.Schema).ConfigureAwait(true)).ShouldBe(before);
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
