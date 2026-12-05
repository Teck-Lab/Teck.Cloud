using Commerce.IntegrationTests.Infrastructure;
using ErrorOr;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Shouldly;
using Teck.Cloud.Commerce.Orders.Application.Orders.Features.ApplyPaymentSnapshot.V1;
using Teck.Cloud.Commerce.Orders.Application.Orders.Responses;
using Teck.Cloud.Commerce.Orders.Domain.Common;
using Teck.Cloud.Commerce.Orders.Infrastructure.Work;
using Wolverine;

namespace Commerce.IntegrationTests.Tests;

internal static class ProviderReconciliationLeaseTestHelpers
{
    internal static async Task<LeaseTokens> ClaimRenewalTwiceAsync(
        NpgsqlDataSource dataSource,
        RenewalJob renewal,
        CancellationToken cancellationToken)
    {
        var store = new ReconciliationJobStore(dataSource);

        // Advance claim times beyond the due date so the live worker cannot race these persisted claims.
        var claimAt = renewal.DueAt.AddSeconds(1);
        var stale = Guid.NewGuid();
        var first = await store.ClaimAsync(claimAt, stale, claimAt.AddMinutes(1), 1, cancellationToken).ConfigureAwait(false);
        first.ShouldHaveSingleItem().LeaseToken.ShouldBe(stale);
        var current = Guid.NewGuid();
        var reclaimAt = claimAt.AddMinutes(2);
        var reclaimed = await store.ClaimAsync(reclaimAt, current, reclaimAt.AddMinutes(1), 1, cancellationToken).ConfigureAwait(false);
        reclaimed.ShouldHaveSingleItem().LeaseToken.ShouldBe(current);
        return new LeaseTokens(stale, current);
    }

    internal static Task<ErrorOr<bool>> ApplyStaleSnapshotAsync(
        CommerceStack stack,
        PaidOrder order,
        RenewalJob renewal,
        Guid staleToken,
        CancellationToken cancellationToken)
    {
        var provider = stack.Stripe.State(order.OrderId);
        var stale = new BillingReconciliation(
            BillingEvidenceStatus.Pending,
            BillingProviderMode.Test,
            StripeProviderFixture.AccountId,
            provider.SessionId,
            provider.SubscriptionId,
            InvoiceId: null,
            ChargeId: null,
            PaymentIntentId: null,
            PaidPeriodStart: null,
            PaidPeriodEnd: null,
            AmountPaidMinor: null,
            Currency: null,
            VerifiedAtUtc: DateTimeOffset.UtcNow,
            FailureCode: null);
        return InvokeOrdersAsync(
            stack,
            order.TenantId,
            new ApplyPaymentSnapshotCommand(order.TenantId, order.OrderId, renewal.JobId, staleToken, stale) { RetrySeconds = 1 },
            cancellationToken);
    }

    internal static async Task<PaidOrder> SettleOrderAsync(
        CommerceKeycloakFixture keycloak,
        CommerceStack stack,
        CancellationToken cancellationToken)
    {
        var accessToken = (await keycloak.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true)).AccessToken;
        using var customer = new CommerceHttp(stack.CustomerGatewayAddress);
        var checkout = await CommerceFlow.CreatePayableOrderAsync(
            stack, customer, accessToken, CommerceTestConfiguration.SharedOfferId, [], cancellationToken).ConfigureAwait(true);
        var paidEvent = "evt_stale_renewal_" + checkout.OrderId.ToString("N");
        stack.Stripe.MarkPaid(checkout.OrderId, stack.Stripe.Now.AddMonths(1));
        await CommerceFlow.WebhookAsync(
            stack, paidEvent, "checkout.session.completed", checkout.OrderId, "checkout.session", cancellationToken).ConfigureAwait(true);
        await CommerceFlow.WaitReceiptCompletedAsync(stack, paidEvent, cancellationToken).ConfigureAwait(true);
        await CommerceFlow.WaitPaymentAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        return new PaidOrder(checkout.OrderId, checkout.SubscriptionId, keycloak.CustomerA.TenantId.ToString("D"), paidEvent);
    }

    internal static async Task<bool> HasPendingRenewalAsync(
        NpgsqlDataSource dataSource,
        Guid orderId,
        CancellationToken cancellationToken)
    {
        var command = dataSource.CreateCommand(
            """SELECT EXISTS (SELECT 1 FROM orders."ReconciliationJobs" WHERE "OrderId" = $1 AND "Kind" = $2 AND "Status" = $3 AND "IsDeleted" = FALSE)""");
        await using var commandLifetime = command.ConfigureAwait(false);
        _ = command.Parameters.AddWithValue(orderId);
        _ = command.Parameters.AddWithValue((int)ReconciliationKind.PaymentRenewalCheck);
        _ = command.Parameters.AddWithValue((int)ReconciliationStatus.Pending);
        return (bool)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
    }

    internal static async Task<RenewalJob> ReadRenewalAsync(
        NpgsqlDataSource dataSource,
        Guid orderId,
        CancellationToken cancellationToken)
    {
        var command = dataSource.CreateCommand(
            """SELECT "Id", "DueAt" FROM orders."ReconciliationJobs" WHERE "OrderId" = $1 AND "Kind" = $2 AND "Status" = $3 AND "IsDeleted" = FALSE""");
        await using var commandLifetime = command.ConfigureAwait(false);
        _ = command.Parameters.AddWithValue(orderId);
        _ = command.Parameters.AddWithValue((int)ReconciliationKind.PaymentRenewalCheck);
        _ = command.Parameters.AddWithValue((int)ReconciliationStatus.Pending);
        var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        await using var readerLifetime = reader.ConfigureAwait(false);
        (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)).ShouldBeTrue("The payment did not leave a pending renewal job.");
        var dueAt = new DateTimeOffset(DateTime.SpecifyKind(reader.GetDateTime(1), DateTimeKind.Utc));
        var result = new RenewalJob(reader.GetGuid(0), dueAt);
        (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)).ShouldBeFalse("The payment left multiple pending renewal jobs.");
        result.DueAt.ShouldBeGreaterThan(DateTimeOffset.UtcNow);
        return result;
    }

    internal static Task<string?> OrderSnapshotAsync(
        NpgsqlDataSource dataSource,
        Guid orderId,
        CancellationToken cancellationToken) =>
        SnapshotAsync(
            dataSource,
            """SELECT jsonb_build_array("PaymentStatus", "Revision", "DesiredRevision", "PaidThrough", "PaymentVerifiedAt", "CheckoutProviderSessionId", "ProviderSubscriptionId", "ProviderMode")::text FROM orders."Orders" WHERE "Id" = $1""",
            cancellationToken,
            orderId);

    internal static Task<string?> JobSnapshotAsync(
        NpgsqlDataSource dataSource,
        Guid jobId,
        CancellationToken cancellationToken) =>
        SnapshotAsync(
            dataSource,
            """SELECT jsonb_build_array("Status", "DueAt", "Attempts", "LeaseToken", "LeaseUntil", "CompletedAt")::text FROM orders."ReconciliationJobs" WHERE "Id" = $1""",
            cancellationToken,
            jobId);

    internal static Task<string?> ReceiptSnapshotAsync(
        NpgsqlDataSource dataSource,
        string eventId,
        CancellationToken cancellationToken) =>
        SnapshotAsync(
            dataSource,
            """SELECT jsonb_build_array("Status", "ProcessedAt", "Attempts", "LastErrorCategory")::text FROM orders."ProviderEventReceipts" WHERE "AccountId" = $1 AND "EventId" = $2""",
            cancellationToken,
            StripeProviderFixture.AccountId,
            eventId);

    internal static async Task<string?> SnapshotAsync(
        NpgsqlDataSource dataSource,
        string sql,
        CancellationToken cancellationToken,
        params object[] parameters)
    {
        var command = dataSource.CreateCommand(sql);
        await using var commandLifetime = command.ConfigureAwait(false);
        foreach (var parameter in parameters)
        {
            _ = command.Parameters.AddWithValue(parameter);
        }

        return (string?)await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<ErrorOr<bool>> InvokeOrdersAsync(
        CommerceStack stack,
        string tenantId,
        object message,
        CancellationToken cancellationToken)
    {
        var scope = stack.Orders.Application.Services.CreateAsyncScope();
        await using var scopeLifetime = scope.ConfigureAwait(false);
        var bus = scope.ServiceProvider.GetRequiredService<IMessageBus>();
        return await bus.InvokeForTenantAsync<ErrorOr<bool>>(tenantId, message, cancellationToken).ConfigureAwait(false);
    }

    internal sealed record PaidOrder(Guid OrderId, Guid SubscriptionId, string TenantId, string PaidEvent);

    internal sealed record RenewalJob(Guid JobId, DateTimeOffset DueAt);

    internal sealed record LeaseTokens(Guid Stale, Guid Current);
}
