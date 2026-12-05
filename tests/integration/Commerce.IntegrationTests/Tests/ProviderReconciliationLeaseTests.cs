using Commerce.IntegrationTests.Infrastructure;
using Npgsql;
using Shouldly;
using Teck.Cloud.Commerce.Orders.Application.Orders.Features.CheckoutWork.V1;
using Xunit;

namespace Commerce.IntegrationTests.Tests;

/// <summary>A late provider result cannot clear or overwrite a reclaimed reconciliation lease.</summary>
/// <param name="keycloak">The shared disposable identity provider.</param>
[Collection(CommerceIntegrationSuite.Name)]
public sealed class ProviderReconciliationLeaseTests(CommerceKeycloakFixture keycloak)
{
    /// <summary>Prevents a stale provider observation from mutating state after a reclaimed lease completes.</summary>
    /// <returns>A task representing the test operation.</returns>
    [Fact]
    public async Task StaleOwnerCannotApplyAfterReclaimAndCompletion()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var stack = await CommerceStack.StartAsync(keycloak, cancellationToken).ConfigureAwait(true);
        await using var dataSource = NpgsqlDataSource.Create(stack.Postgres.Orders.ConnectionString);
        var order = await ProviderReconciliationLeaseTestHelpers.SettleOrderAsync(keycloak, stack, cancellationToken).ConfigureAwait(true);
        await BoundedWait.UntilAsync(
            token => ProviderReconciliationLeaseTestHelpers.HasPendingRenewalAsync(dataSource, order.OrderId, token),
            TimeSpan.FromSeconds(30),
            "The paid order did not persist its renewal job.",
            cancellationToken).ConfigureAwait(true);
        var renewal = await ProviderReconciliationLeaseTestHelpers.ReadRenewalAsync(dataSource, order.OrderId, cancellationToken).ConfigureAwait(true);
        var tokens = await ProviderReconciliationLeaseTestHelpers.ClaimRenewalTwiceAsync(dataSource, renewal, cancellationToken).ConfigureAwait(true);
        var completed = await ProviderReconciliationLeaseTestHelpers.InvokeOrdersAsync(
            stack,
            order.TenantId,
            new CompleteReconciliationJobCommand(order.TenantId, order.OrderId, renewal.JobId, tokens.Current),
            cancellationToken).ConfigureAwait(true);
        completed.IsError.ShouldBeFalse();
        completed.Value.ShouldBeTrue();

        var beforeOrder = await ProviderReconciliationLeaseTestHelpers.OrderSnapshotAsync(dataSource, order.OrderId, cancellationToken).ConfigureAwait(true);
        var beforeJob = await ProviderReconciliationLeaseTestHelpers.JobSnapshotAsync(dataSource, renewal.JobId, cancellationToken).ConfigureAwait(true);
        var beforeReceipt = await ProviderReconciliationLeaseTestHelpers.ReceiptSnapshotAsync(dataSource, order.PaidEvent, cancellationToken).ConfigureAwait(true);
        var stale = await ProviderReconciliationLeaseTestHelpers.ApplyStaleSnapshotAsync(stack, order, renewal, tokens.Stale, cancellationToken).ConfigureAwait(true);
        stale.IsError.ShouldBeFalse();
        stale.Value.ShouldBeFalse();
        (await ProviderReconciliationLeaseTestHelpers.OrderSnapshotAsync(dataSource, order.OrderId, cancellationToken).ConfigureAwait(true)).ShouldBe(beforeOrder);
        (await ProviderReconciliationLeaseTestHelpers.JobSnapshotAsync(dataSource, renewal.JobId, cancellationToken).ConfigureAwait(true)).ShouldBe(beforeJob);
        (await ProviderReconciliationLeaseTestHelpers.ReceiptSnapshotAsync(dataSource, order.PaidEvent, cancellationToken).ConfigureAwait(true)).ShouldBe(beforeReceipt);
    }
}
