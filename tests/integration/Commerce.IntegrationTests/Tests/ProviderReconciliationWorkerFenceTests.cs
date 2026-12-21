using System.Globalization;
using Commerce.IntegrationTests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Shouldly;
using Teck.Cloud.Commerce.Orders.Application.Orders.Responses;
using Teck.Cloud.Commerce.Orders.Application.Orders.Settings;
using Teck.Cloud.Commerce.Orders.Domain.Common;
using Teck.Cloud.Commerce.Orders.Host.Workers;
using Teck.Cloud.Commerce.Orders.Infrastructure.Work;
using Wolverine;
using Xunit;

namespace Commerce.IntegrationTests.Tests;

/// <summary>Runs the production payment worker over both payment job kinds under one order fence.</summary>
/// <param name="keycloak">The shared disposable identity provider.</param>
[Collection(CommerceIntegrationSuite.Name)]
public sealed class ProviderReconciliationWorkerFenceTests(CommerceKeycloakFixture keycloak)
{
    /// <summary>A contender worker must defer without a provider call or receipt settlement.</summary>
    /// <returns>The worker-fence assertion task.</returns>
    [Fact]
    public async Task PaymentFenceSerializesVerificationAndRenewalWorkerClaims()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var stack = await CommerceStack.StartAsync(keycloak, cancellationToken).ConfigureAwait(true);
        var order = await ProviderReconciliationLeaseTestHelpers.SettleOrderAsync(keycloak, stack, cancellationToken)
            .ConfigureAwait(true);
        var hostServices = stack.Orders.Application.Services;
        await QuiesceHostWorkerAsync(hostServices, cancellationToken).ConfigureAwait(true);

        var receiptId = await InsertReceiptAsync(stack, order.TenantId, order.OrderId, cancellationToken).ConfigureAwait(true);
        var jobs = await InsertPaymentJobsAsync(stack, order.TenantId, order.OrderId, cancellationToken).ConfigureAwait(true);
        await AssertOnlySeededJobsDueAsync(stack, jobs, cancellationToken).ConfigureAwait(true);
        var billingScope = hostServices.CreateAsyncScope();
        await using var billingLifetime = billingScope.ConfigureAwait(true);
        var gate = new GatedBilling(billingScope.ServiceProvider.GetRequiredService<ICommerceBilling>(), order);
        await RunWorkersAsync(stack, hostServices, jobs, receiptId, gate, cancellationToken).ConfigureAwait(true);
    }

    private static async Task QuiesceHostWorkerAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        var worker = services.GetServices<IHostedService>().OfType<ProviderReconciliationWorker>().Single();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        await StopWorkerAsync(worker, deadline.Token).ConfigureAwait(true);
        Console.WriteLine("payment-fence: host worker quiesced before seeding");
    }

    private static async Task RunWorkersAsync(
        CommerceStack stack,
        IServiceProvider hostServices,
        SeededJobs jobs,
        Guid receiptId,
        GatedBilling gate,
        CancellationToken cancellationToken)
    {
        var dataSource = NpgsqlDataSource.Create(stack.Postgres.Orders.ConnectionString);
        await using var dataSourceLifetime = dataSource.ConfigureAwait(true);
        var firstBus = hostServices.CreateAsyncScope();
        await using var firstBusLifetime = firstBus.ConfigureAwait(true);
        var secondBus = hostServices.CreateAsyncScope();
        await using var secondBusLifetime = secondBus.ConfigureAwait(true);
        var firstServices = CreateWorkerServices(firstBus.ServiceProvider, dataSource, gate);
        await using var firstServicesLifetime = firstServices.ConfigureAwait(true);
        var secondServices = CreateWorkerServices(secondBus.ServiceProvider, dataSource, gate);
        await using var secondServicesLifetime = secondServices.ConfigureAwait(true);
        var firstLog = new WorkerLog();
        var secondLog = new WorkerLog();
        using var first = CreateWorker(firstServices, firstLog);
        using var second = CreateWorker(secondServices, secondLog);
        var observed = new Observation();
        var failed = false;
        try
        {
            await first.StartAsync(cancellationToken).ConfigureAwait(true);
            await ObserveContentionAsync(stack, jobs, receiptId, gate, second, observed, cancellationToken).ConfigureAwait(true);
            gate.Release();
        }
        catch (Exception)
        {
            failed = true;
            await CaptureFailureStateAsync(stack, jobs, receiptId, observed).ConfigureAwait(true);
            throw;
        }
        finally
        {
            try
            {
                gate.Cancel();
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                await Task.WhenAll(StopWorkerAsync(first, cleanup.Token), StopWorkerAsync(second, cleanup.Token)).ConfigureAwait(true);
            }
            catch (Exception) when (failed)
            {
                Console.WriteLine("payment-fence: worker cleanup did not complete");
            }
            finally
            {
                WriteEvidence(observed, gate, firstLog, secondLog);
            }
        }

        gate.UnexpectedCalls.ShouldBe(0, "Only the seeded tenant, order and subscription may reach billing.");
    }

    private static async Task ObserveContentionAsync(
        CommerceStack stack,
        SeededJobs jobs,
        Guid receiptId,
        GatedBilling gate,
        ProviderReconciliationWorker contender,
        Observation observed,
        CancellationToken cancellationToken)
    {
        await gate.FirstStarted.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(true);
        observed.Rows = await ReadJobStatesAsync(stack, jobs, cancellationToken).ConfigureAwait(true);
        observed.Owner = observed.Rows.Single(row => row.LeaseLive).Kind;
        observed.Rows.Count.ShouldBe(2);
        Console.WriteLine($"payment-fence: target gate entered; owner={observed.Owner}");
        await contender.StartAsync(cancellationToken).ConfigureAwait(true);
        observed.ContenderStarted = true;
        await BoundedWait.UntilAsync(
            async probe =>
            {
                var rows = await ReadJobStatesAsync(stack, jobs, probe).ConfigureAwait(true);
                observed.Rows = rows;
                return rows.Count == 2
                    && rows.Exists(row => row.Kind == observed.Owner && row.LeaseLive)
                    && rows.Exists(row => row.Kind != observed.Owner && !row.LeaseHeld && row.Attempts > 0 && row.Deferred);
            },
            TimeSpan.FromSeconds(15),
            "The contender did not defer while the owner held the payment fence.",
            cancellationToken).ConfigureAwait(true);
        observed.DeferralObserved = true;
        gate.Calls.ShouldBe(1, "Only the fence owner may call the provider.");
        observed.ReceiptPending = await ReceiptPendingAsync(stack, receiptId, cancellationToken).ConfigureAwait(true);
        observed.ReceiptPending.ShouldBe(expected: true);
    }

    private static ServiceProvider CreateWorkerServices(IServiceProvider busScope, NpgsqlDataSource dataSource, GatedBilling gate)
    {
        var services = new ServiceCollection();
        _ = services.AddSingleton(busScope.GetRequiredService<IMessageBus>());
        _ = services.AddSingleton<ICommerceBilling>(gate);
        _ = services.AddScoped(_ => new ReconciliationJobStore(dataSource));
        _ = services.AddScoped(_ => new OrderWorkStore(dataSource));
        _ = services.AddScoped(_ => new ProviderReceiptStore(dataSource));
        return services.BuildServiceProvider();
    }

    private static async Task StopWorkerAsync(ProviderReconciliationWorker worker, CancellationToken cancellationToken)
    {
        await worker.StopAsync(cancellationToken).ConfigureAwait(true);
        if (worker.ExecuteTask is { } execution)
        {
            await execution.WaitAsync(cancellationToken).ConfigureAwait(true);
            execution.IsCompletedSuccessfully.ShouldBeTrue();
        }
    }

    private static ProviderReconciliationWorker CreateWorker(ServiceProvider services, WorkerLog log) =>
        new(
            services.GetRequiredService<IServiceScopeFactory>(),
            TimeProvider.System,
            Options.Create(new ProviderWorkOptions
            {
                ScanIntervalSeconds = 1,
                BatchSize = 1,
                LeaseSeconds = 30,
                RetrySeconds = 1,
            }),
            log);

    private static async Task<bool> ReceiptPendingAsync(CommerceStack stack, Guid receiptId, CancellationToken cancellationToken) =>
        await Db.ScalarAsync(
            stack.Postgres.Orders.ConnectionString,
            """SELECT count(*) FROM orders."ProviderEventReceipts" WHERE "Id" = $1 AND "Status" = 1 AND "ProcessedAt" IS NULL AND "Attempts" = 0 AND "LastErrorCategory" IS NULL""",
            cancellationToken,
            receiptId).ConfigureAwait(true) == 1;

    private static async Task AssertOnlySeededJobsDueAsync(CommerceStack stack, SeededJobs jobs, CancellationToken cancellationToken)
    {
        var connectionString = stack.Postgres.Orders.ConnectionString;
        const string dueCount = """SELECT count(*) FROM orders."ReconciliationJobs" WHERE "Status" = 1 AND "IsDeleted" = FALSE AND "DueAt" <= now() AND ("LeaseUntil" IS NULL OR "LeaseUntil" <= now())""";
        (await Db.ScalarAsync(connectionString, dueCount, cancellationToken).ConfigureAwait(true)).ShouldBe(2);
        (await Db.ScalarAsync(connectionString, dueCount + """ AND "Id" IN ($1, $2)""", cancellationToken, jobs.Verification, jobs.Renewal)
            .ConfigureAwait(true)).ShouldBe(2);
        Console.WriteLine("payment-fence: due jobs=2 (verification and renewal)");
    }

    private static async Task CaptureFailureStateAsync(CommerceStack stack, SeededJobs jobs, Guid receiptId, Observation observed)
    {
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            observed.Rows = await ReadJobStatesAsync(stack, jobs, deadline.Token).ConfigureAwait(true);
            observed.ReceiptPending = await ReceiptPendingAsync(stack, receiptId, deadline.Token).ConfigureAwait(true);
        }
        catch (Exception exception)
        {
            Console.WriteLine($"payment-fence: fresh failure snapshot incomplete ({exception.GetType().Name}); showing last observation");
        }
    }

    private static void WriteEvidence(Observation observed, GatedBilling gate, WorkerLog first, WorkerLog second)
    {
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"payment-fence: gate={gate.Entered}; owner={observed.Owner?.ToString() ?? "unknown"}; contender-started={observed.ContenderStarted}; deferral-observed={observed.DeferralObserved}; receipt-pending={observed.ReceiptPending?.ToString() ?? "unknown"}; matching-calls={gate.Calls}; unexpected-calls={gate.UnexpectedCalls}"));
        Console.WriteLine($"payment-fence: owner-worker events 1={first.ScanFailed},2={first.WorkFailed}; contender-worker events 1={second.ScanFailed},2={second.WorkFailed}");
        foreach (var row in observed.Rows)
        {
            var knownRole = row.Kind == observed.Owner ? "owner" : "contender";
            var role = observed.Owner is null ? "unknown" : knownRole;
            var lease = (row.LeaseHeld, row.LeaseLive) switch
            {
                (true, true) => "live",
                (true, false) => "expired",
                _ => "absent",
            };
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"payment-fence: job={row.Kind}; role={role}; lease={lease}; attempts={row.Attempts}; category={row.Category}"));
        }
    }

    private static async Task<List<JobState>> ReadJobStatesAsync(
        CommerceStack stack,
        SeededJobs jobs,
        CancellationToken cancellationToken)
    {
        var connection = new NpgsqlConnection(stack.Postgres.Orders.ConnectionString);
        await using var connectionLifetime = connection.ConfigureAwait(false);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        var command = new NpgsqlCommand(
            "SELECT \"Kind\", \"LeaseToken\" IS NOT NULL, COALESCE(\"LeaseUntil\" > now(), FALSE), \"Attempts\", \"LastErrorCategory\" " +
            "FROM orders.\"ReconciliationJobs\" WHERE \"Id\" IN ($1, $2) AND \"IsDeleted\" = FALSE ORDER BY \"Kind\"",
            connection);
        await using var commandLifetime = command.ConfigureAwait(false);
        _ = command.Parameters.AddWithValue(jobs.Verification);
        _ = command.Parameters.AddWithValue(jobs.Renewal);
        var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        await using var readerLifetime = reader.ConfigureAwait(false);
        var states = new List<JobState>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var category = await reader.IsDBNullAsync(4, cancellationToken).ConfigureAwait(false) ? null : reader.GetString(4);
            var deferred = string.Equals(category, "payment_fence_busy", StringComparison.Ordinal);
            var sanitizedCategory = category is null ? "none" : "other";
            states.Add(new JobState(
                (ReconciliationKind)reader.GetInt32(0),
                reader.GetBoolean(1),
                reader.GetBoolean(2),
                reader.GetInt32(3),
                deferred,
                deferred ? "payment_fence_busy" : sanitizedCategory));
        }

        return states;
    }

    private static async Task<SeededJobs> InsertPaymentJobsAsync(
        CommerceStack stack,
        string tenantId,
        Guid orderId,
        CancellationToken cancellationToken)
    {
        var connection = new NpgsqlConnection(stack.Postgres.Orders.ConnectionString);
        await using var connectionLifetime = connection.ConfigureAwait(false);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        var delete = new NpgsqlCommand(
            """DELETE FROM orders."ReconciliationJobs" WHERE "OrderId" = $1 AND "Kind" IN (2, 3)""",
            connection);
        await using (delete.ConfigureAwait(false))
        {
            _ = delete.Parameters.AddWithValue(orderId);
            _ = await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        var insert = new NpgsqlCommand(
            """INSERT INTO orders."ReconciliationJobs" ("Id", "CreatedAt", "UpdatedOn", "IsDeleted", "TenantId", "OrderId", "Kind", "Status", "DueAt", "Attempts") VALUES ($1, now(), now(), FALSE, $2, $3, 2, 1, now(), 0), ($4, now(), now(), FALSE, $2, $3, 3, 1, now(), 0)""",
            connection);
        await using var commandLifetime = insert.ConfigureAwait(false);
        var jobs = new SeededJobs(Guid.NewGuid(), Guid.NewGuid());
        _ = insert.Parameters.AddWithValue(jobs.Verification);
        _ = insert.Parameters.AddWithValue(tenantId);
        _ = insert.Parameters.AddWithValue(orderId);
        _ = insert.Parameters.AddWithValue(jobs.Renewal);
        (await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false)).ShouldBe(2);
        return jobs;
    }

    private static async Task<Guid> InsertReceiptAsync(
        CommerceStack stack,
        string tenantId,
        Guid orderId,
        CancellationToken cancellationToken)
    {
        var receiptId = Guid.NewGuid();
        var connection = new NpgsqlConnection(stack.Postgres.Orders.ConnectionString);
        await using var connectionLifetime = connection.ConfigureAwait(false);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        var command = new NpgsqlCommand(
            """INSERT INTO orders."ProviderEventReceipts" ("Id", "CreatedAt", "UpdatedOn", "IsDeleted", "AccountId", "EventId", "EventType", "PayloadHash", "ReceivedAt", "Status", "Attempts", "OrderId", "TenantId") VALUES ($1, now(), now(), FALSE, $2, $3, 'checkout.session.completed', 'worker-fence', now(), 1, 0, $4, $5);""",
            connection);
        await using var commandLifetime = command.ConfigureAwait(false);
        _ = command.Parameters.AddWithValue(receiptId);
        _ = command.Parameters.AddWithValue(StripeProviderFixture.AccountId);
        _ = command.Parameters.AddWithValue("evt_worker_fence_" + receiptId.ToString("N"));
        _ = command.Parameters.AddWithValue(orderId);
        _ = command.Parameters.AddWithValue(tenantId);
        _ = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        return receiptId;
    }

    private sealed record SeededJobs(Guid Verification, Guid Renewal);

    private sealed record JobState(ReconciliationKind Kind, bool LeaseHeld, bool LeaseLive, int Attempts, bool Deferred, string Category);

    private sealed class Observation
    {
        internal List<JobState> Rows { get; set; } = [];

        internal ReconciliationKind? Owner { get; set; }

        internal bool ContenderStarted { get; set; }

        internal bool DeferralObserved { get; set; }

        internal bool? ReceiptPending { get; set; }
    }

    private sealed class WorkerLog : ILogger<ProviderReconciliationWorker>
    {
        private int _events;

        internal bool ScanFailed => (Volatile.Read(ref _events) & 1) != 0;

        internal bool WorkFailed => (Volatile.Read(ref _events) & 2) != 0;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (eventId.Id is 1 or 2)
            {
                _ = Interlocked.Or(ref _events, eventId.Id);
            }
        }
    }

    private sealed class GatedBilling(ICommerceBilling inner, ProviderReconciliationLeaseTestHelpers.PaidOrder target) : ICommerceBilling
    {
        private readonly TaskCompletionSource _firstStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Guid _tenantId = Guid.Parse(target.TenantId);
        private int _calls;
        private int _unexpectedCalls;

#pragma warning disable VSTHRD003 // Test-owned continuation; awaited only under the test's bounded deadline.
        internal Task FirstStarted => _firstStarted.Task;
#pragma warning restore VSTHRD003

        internal int Calls => Volatile.Read(ref _calls);

        internal bool Entered => _firstStarted.Task.IsCompletedSuccessfully;

        internal int UnexpectedCalls => Volatile.Read(ref _unexpectedCalls);

        public async Task<BillingReconciliation> ReconcileAsync(BillingOrder order, CancellationToken cancellationToken)
        {
            if (order.TenantId != _tenantId || order.OrderId != target.OrderId || order.SubscriptionId != target.SubscriptionId)
            {
                _ = Interlocked.Increment(ref _unexpectedCalls);
                throw new InvalidOperationException("The fence test received billing work for an unexpected order.");
            }

            if (Interlocked.Increment(ref _calls) == 1)
            {
                _ = _firstStarted.TrySetResult();
                await _release.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }

            return await inner.ReconcileAsync(order, cancellationToken).ConfigureAwait(false);
        }

        public Task<BillingPriceVerification> ValidatePriceAsync(BillingPrice price, CancellationToken cancellationToken) =>
            inner.ValidatePriceAsync(price, cancellationToken);

        public Task<BillingCheckout> CreateAsync(BillingOrder order, CancellationToken cancellationToken) =>
            inner.CreateAsync(order, cancellationToken);

        public Task<BillingCheckout> RecoverAsync(BillingOrder order, CancellationToken cancellationToken) =>
            inner.RecoverAsync(order, cancellationToken);

        public BillingNotice? ParseWebhook(string rawBody, string signatureHeader) =>
            inner.ParseWebhook(rawBody, signatureHeader);

        internal void Release() => _ = _release.TrySetResult();

        internal void Cancel() => _ = _release.TrySetCanceled(new CancellationToken(canceled: true));
    }
}
