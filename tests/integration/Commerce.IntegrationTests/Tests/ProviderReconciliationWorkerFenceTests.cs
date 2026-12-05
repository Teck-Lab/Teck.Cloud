using Commerce.IntegrationTests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Shouldly;
using Teck.Cloud.Commerce.Orders.Application.Orders.Responses;
using Teck.Cloud.Commerce.Orders.Application.Orders.Settings;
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
#pragma warning disable MA0051 // The setup intentionally keeps both worker lifecycles in one scenario.
    /// <summary>A contender worker must defer without a provider call or receipt settlement.</summary>
    /// <returns>The worker-fence assertion task.</returns>
    [Fact]
    public async Task PaymentFenceSerializesVerificationAndRenewalWorkerClaims()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var stack = await keycloak.StackAsync(cancellationToken).ConfigureAwait(true);
        var order = await ProviderReconciliationLeaseTestHelpers.SettleOrderAsync(keycloak, stack, cancellationToken)
            .ConfigureAwait(true);
        await using var auxiliary = await stack.StartAuxiliaryOrdersHostAsync(cancellationToken).ConfigureAwait(true);
        await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(true);
        await stack.StopOrdersAsync(cancellationToken).ConfigureAwait(true);
        try
        {
            await using var dataSource = NpgsqlDataSource.Create(stack.Postgres.Orders.ConnectionString);
            var receiptId = await InsertReceiptAsync(stack, order.TenantId, order.OrderId, cancellationToken).ConfigureAwait(true);
            await InsertPaymentJobsAsync(stack, order.TenantId, order.OrderId, cancellationToken).ConfigureAwait(true);

            var billingScope = auxiliary.Application.Services.CreateAsyncScope();
            await using var billingLifetime = billingScope.ConfigureAwait(true);
            var busScope = auxiliary.Application.Services.CreateAsyncScope();
            await using var busLifetime = busScope.ConfigureAwait(true);
            var gate = new GatedBilling(billingScope.ServiceProvider.GetRequiredService<ICommerceBilling>());
            var bus = busScope.ServiceProvider.GetRequiredService<IMessageBus>();
            var services = new ServiceCollection();
            _ = services.AddSingleton(bus);
            _ = services.AddSingleton<ICommerceBilling>(gate);
            _ = services.AddScoped(_ => new ReconciliationJobStore(dataSource));
            _ = services.AddScoped(_ => new OrderWorkStore(dataSource));
            _ = services.AddScoped(_ => new ProviderReceiptStore(dataSource));
            await using var workerServices = services.BuildServiceProvider();
            using var first = CreateWorker(workerServices, leaseSeconds: 30);
            using var second = CreateWorker(workerServices, leaseSeconds: 30);
            try
            {
                await first.StartAsync(cancellationToken).ConfigureAwait(true);
                await second.StartAsync(cancellationToken).ConfigureAwait(true);
                await gate.FirstStarted.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(true);
                await BoundedWait.UntilAsync(
                    async probe => await ContenderDeferredAsync(stack, order.OrderId, probe).ConfigureAwait(true),
                    TimeSpan.FromSeconds(15),
                    "The contender did not defer while the owner held the payment fence.",
                    cancellationToken).ConfigureAwait(true);

                gate.Calls.ShouldBe(1, "Only the fence owner may call the provider.");
                (await Db.ScalarAsync(
                    stack.Postgres.Orders.ConnectionString,
                    """SELECT count(*) FROM orders."ProviderEventReceipts" WHERE "Id" = $1 AND "Status" = 1 AND "ProcessedAt" IS NULL AND "Attempts" = 0 AND "LastErrorCategory" IS NULL""",
                    cancellationToken,
                    receiptId).ConfigureAwait(true)).ShouldBe(1);
                gate.Release();
                await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(true);
            }
            finally
            {
                await first.StopAsync(CancellationToken.None).ConfigureAwait(true);
                await second.StopAsync(CancellationToken.None).ConfigureAwait(true);
            }
        }
        finally
        {
            await stack.StartOrdersAsync(cancellationToken).ConfigureAwait(true);
        }
    }

#pragma warning restore MA0051
    private static ProviderReconciliationWorker CreateWorker(ServiceProvider services, int leaseSeconds) =>
        new(
            services.GetRequiredService<IServiceScopeFactory>(),
            TimeProvider.System,
            Options.Create(new ProviderWorkOptions
            {
                ScanIntervalSeconds = 1,
                BatchSize = 1,
                LeaseSeconds = leaseSeconds,
                RetrySeconds = 1,
            }),
            NullLogger<ProviderReconciliationWorker>.Instance);

    private static async Task<bool> ContenderDeferredAsync(
        CommerceStack stack,
        Guid orderId,
        CancellationToken cancellationToken)
    {
        var states = await ReadJobStatesAsync(stack, orderId, cancellationToken).ConfigureAwait(false);
        return states.Take(2).Count(state => state.LeaseHeld) == 1
            && states.Exists(state => string.Equals(state.ErrorCategory, "payment_fence_busy", StringComparison.Ordinal))
            && states.Select(state => state.Kind).Distinct().Take(3).Count() == 2;
    }

    private static async Task<List<JobState>> ReadJobStatesAsync(
        CommerceStack stack,
        Guid orderId,
        CancellationToken cancellationToken)
    {
        var connection = new NpgsqlConnection(stack.Postgres.Orders.ConnectionString);
        await using var connectionLifetime = connection.ConfigureAwait(false);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        var command = new NpgsqlCommand(
            """SELECT "Kind", "LeaseToken" IS NOT NULL, "LastErrorCategory" FROM orders."ReconciliationJobs" WHERE "OrderId" = $1 AND "Kind" IN (2, 3) AND "IsDeleted" = FALSE""",
            connection);
        await using var commandLifetime = command.ConfigureAwait(false);
        _ = command.Parameters.AddWithValue(orderId);
        var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        await using var readerLifetime = reader.ConfigureAwait(false);
        var states = new List<JobState>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var errorCategory = await reader.IsDBNullAsync(2, cancellationToken).ConfigureAwait(false)
                ? null
                : reader.GetString(2);
            states.Add(new JobState(reader.GetInt32(0), reader.GetBoolean(1), errorCategory));
        }

        return states;
    }

    private static async Task InsertPaymentJobsAsync(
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
        _ = insert.Parameters.AddWithValue(Guid.NewGuid());
        _ = insert.Parameters.AddWithValue(tenantId);
        _ = insert.Parameters.AddWithValue(orderId);
        _ = insert.Parameters.AddWithValue(Guid.NewGuid());
        _ = await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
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

    private sealed record JobState(int Kind, bool LeaseHeld, string? ErrorCategory);

    private sealed class GatedBilling(ICommerceBilling inner) : ICommerceBilling
    {
        private readonly TaskCompletionSource _firstStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _calls;

#pragma warning disable VSTHRD003 // Test-owned continuation; awaited only under the test's bounded deadline.
        internal Task FirstStarted => _firstStarted.Task;
#pragma warning restore VSTHRD003

        internal int Calls => Volatile.Read(ref _calls);

        public async Task<BillingReconciliation> ReconcileAsync(BillingOrder order, CancellationToken cancellationToken)
        {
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
    }
}
