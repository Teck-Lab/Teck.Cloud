using System.Text;
using Commerce.IntegrationTests.Infrastructure;
using Shouldly;
using Teck.Cloud.Commerce.Contracts;
using Wolverine;
using Wolverine.Util;
using Xunit;

namespace Commerce.IntegrationTests.Tests;

/// <summary>Literal approved-baseline v1 JSON envelopes replayed through both broker and outbox paths.</summary>
/// <param name="keycloak">The shared disposable identity provider.</param>
[Collection(CommerceIntegrationSuite.Name)]
public sealed class CommerceBaselineReplayTests(CommerceKeycloakFixture keycloak)
{
    /// <summary>
    /// The candidate must consume a baseline literal desired broker envelope and a baseline literal state
    /// outbox envelope. The current producers are deliberately not used for either body.
    /// </summary>
    /// <returns>The baseline replay assertion task.</returns>
#pragma warning disable MA0051 // The ordered baseline replay is one acceptance proof.
    [Fact]
    public async Task BaselineDesiredBrokerAndStateOutboxReplayConsumeOnce()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var stack = await keycloak.StackAsync(cancellationToken).ConfigureAwait(true);
        var customerToken = (await keycloak.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true)).AccessToken;
        var staffToken = await keycloak.StaffTokenAsync(keycloak.StaffFull, cancellationToken).ConfigureAwait(true);
        using var customer = new CommerceHttp(stack.CustomerGatewayAddress);
        using var admin = new CommerceHttp(stack.AdminGatewayAddress);
        var checkout = await CommerceFlow.ActivateAsync(
            stack,
            customer,
            admin,
            keycloak.CustomerA,
            customerToken,
            staffToken,
            "shared",
            [],
            cancellationToken).ConfigureAwait(true);
        var capture = await CommerceMessageCapture.StartAsync(stack, cancellationToken).ConfigureAwait(true);
        var ordersConnection = stack.Postgres.Orders.ConnectionString;
        var licensingConnection = stack.Postgres.Licensing.ConnectionString;
        var tenant = keycloak.CustomerA.TenantId;
        var now = DateTimeOffset.UtcNow;
        var notAfter = now.AddHours(2);
        try
        {
            await stack.StopOrdersAsync(cancellationToken).ConfigureAwait(true);

            var desiredRevision = await CommerceFlow.DesiredRevisionAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
            var desiredMessageId = Guid.NewGuid();
            var baselineDesired = BaselineBroker(
                CommerceMessaging.LicenseDesired,
                desiredMessageId,
                typeof(LicenseDesiredEvent).ToMessageTypeName(),
                tenant,
                DesiredBaseline(
                    desiredMessageId,
                    now,
                    tenant,
                    checkout.OrderId,
                    checkout.SubscriptionId,
                    desiredRevision + 1,
                    notAfter));
            _ = await SetDesiredAsync(ordersConnection, checkout.OrderId, desiredRevision + 1, notAfter, cancellationToken).ConfigureAwait(true);
            await capture.ReplayBrokerAsync(baselineDesired, cancellationToken).ConfigureAwait(true);
            await WaitInboxAsync(licensingConnection, "licensing_messages", desiredMessageId, cancellationToken).ConfigureAwait(true);

            var stateMessageId = Guid.NewGuid();
            var baselineState = BaselineOutbox(
                stateMessageId,
                typeof(LicenseStateEvent).ToMessageTypeName(),
                tenant,
                StateBaseline(
                    stateMessageId,
                    now,
                    tenant,
                    checkout.OrderId,
                    checkout.SubscriptionId,
                    desiredRevision + 2,
                    notAfter));
            _ = await SetDesiredAsync(ordersConnection, checkout.OrderId, desiredRevision + 2, notAfter, cancellationToken).ConfigureAwait(true);
            (await Db.ScalarAsync(
                ordersConnection,
                "SELECT \"DesiredRevision\" FROM orders.\"Orders\" WHERE \"Id\" = $1",
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true)).ShouldBe((long)desiredRevision + 2);
            await capture.ReplayOutboxAsync(baselineState, tenant, CommerceMessaging.LicenseState, cancellationToken).ConfigureAwait(true);
            await stack.StartOrdersAsync(cancellationToken).ConfigureAwait(true);
            await WaitInboxAsync(ordersConnection, "orders_messaging", stateMessageId, cancellationToken).ConfigureAwait(true);

            var expectedApplied = (long)desiredRevision + 2;
            await BoundedWait.UntilAsync(
                async probe => await Db.ScalarAsync(
                    ordersConnection,
                    "SELECT \"AppliedDesiredRevision\" FROM orders.\"Orders\" WHERE \"Id\" = $1",
                    probe,
                    checkout.OrderId).ConfigureAwait(true) == expectedApplied,
                TimeSpan.FromSeconds(60),
                "The baseline state envelope did not apply its desired generation.",
                cancellationToken).ConfigureAwait(true);
            (await Db.ScalarAsync(
                ordersConnection,
                "SELECT \"LicenseState\" FROM orders.\"Orders\" WHERE \"Id\" = $1",
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true)).ShouldBe(2);
            (await Db.TextAsync(
                licensingConnection,
                "SELECT source_message_id::text FROM licensing.license_grants WHERE tenant_id = $1 AND order_id = $2 AND subscription_id = $3 AND desired_revision = $4",
                cancellationToken,
                tenant.ToString("D"),
                checkout.OrderId,
                checkout.SubscriptionId,
                (long)desiredRevision + 1).ConfigureAwait(true)).ShouldBe(desiredMessageId.ToString("D"));
            (await Db.ScalarAsync(
                licensingConnection,
                "SELECT count(*) FROM licensing.license_grants WHERE tenant_id = $1 AND order_id = $2 AND subscription_id = $3 AND desired_revision = $4",
                cancellationToken,
                tenant.ToString("D"),
                checkout.OrderId,
                checkout.SubscriptionId,
                (long)desiredRevision + 1).ConfigureAwait(true)).ShouldBe(1);
        }
        finally
        {
            if (!stack.Orders.IsRunning)
            {
                await stack.Orders.StartAsync(CancellationToken.None).ConfigureAwait(true);
            }

            await capture.DisposeAsync().ConfigureAwait(true);
        }
    }

#pragma warning restore MA0051

    /// <summary>Frozen from the approved baseline v1 producer at a17e774; do not rebuild from current event types.</summary>
    /// <param name="messageId">The stable baseline message identity.</param>
    /// <param name="occurredAt">The baseline occurrence instant.</param>
    /// <param name="tenant">The tenant binding.</param>
    /// <param name="orderId">The order binding.</param>
    /// <param name="subscriptionId">The subscription binding.</param>
    /// <param name="revision">The desired generation.</param>
    /// <param name="notAfter">The desired expiry.</param>
    /// <returns>The frozen JSON payload.</returns>
    private static string DesiredBaseline(
        Guid messageId,
        DateTimeOffset occurredAt,
        Guid tenant,
        Guid orderId,
        Guid subscriptionId,
        uint revision,
        DateTimeOffset notAfter) =>
        $$"""
        {"messageId":"{{messageId:D}}","occurredAt":"{{occurredAt:O}}","tenantId":"{{tenant:D}}","orderId":"{{orderId:D}}","subscriptionId":"{{subscriptionId:D}}","revision":{{revision}},"enabled":true,"tier":"shared","addOnCodes":[],"notAfter":"{{notAfter:O}}"}
        """;

    private static string StateBaseline(
        Guid messageId,
        DateTimeOffset occurredAt,
        Guid tenant,
        Guid orderId,
        Guid subscriptionId,
        uint revision,
        DateTimeOffset expiresAt) =>
        $$"""
        {"messageId":"{{messageId:D}}","occurredAt":"{{occurredAt:O}}","tenantId":"{{tenant:D}}","orderId":"{{orderId:D}}","subscriptionId":"{{subscriptionId:D}}","revision":{{revision}},"desiredRevision":{{revision}},"state":"active","licenseRevision":1,"keyId":"K1","expiresAt":"{{expiresAt:O}}"}
        """;

    private static CapturedBrokerMessage BaselineBroker(
        string exchange,
        Guid messageId,
        string messageType,
        Guid tenant,
        string payload)
    {
        var body = Encoding.UTF8.GetBytes(payload);
        return new CapturedBrokerMessage(
            exchange,
            messageId,
            messageType,
            "application/json",
            tenant.ToString("D"),
            body,
            new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["tenant-id"] = Encoding.UTF8.GetBytes(tenant.ToString("D")),
            });
    }

    private static PersistedOutboxEnvelope BaselineOutbox(
        Guid messageId,
        string messageType,
        Guid tenant,
        string payload)
    {
        var body = Encoding.UTF8.GetBytes(payload);
        var envelope = new Envelope
        {
            Id = messageId,
            MessageType = messageType,
            ContentType = "application/json",
            Data = body,
            TenantId = tenant.ToString("D"),
        };
        envelope.Headers["tenant-id"] = tenant.ToString("D");
        return new PersistedOutboxEnvelope(messageId, messageType, envelope);
    }

    private static Task<int> SetDesiredAsync(
        string connectionString,
        Guid orderId,
        uint revision,
        DateTimeOffset notAfter,
        CancellationToken cancellationToken) =>
        Db.ExecuteAsync(
            connectionString,
            "UPDATE orders.\"Orders\" SET \"DesiredRevision\" = $2, \"DesiredEnabled\" = TRUE, \"DesiredNotAfter\" = $3 WHERE \"Id\" = $1",
            cancellationToken,
            orderId,
            (long)revision,
            notAfter);

    private static Task WaitInboxAsync(
        string connectionString,
        string schema,
        Guid messageId,
        CancellationToken cancellationToken) =>
        BoundedWait.UntilAsync(
            async probe => await Db.ScalarAsync(
                connectionString,
                $"SELECT count(*) FROM {schema}.wolverine_incoming_envelopes WHERE id = $1",
                probe,
                messageId).ConfigureAwait(true) == 1,
            TimeSpan.FromSeconds(60),
            "The baseline envelope was not handled by the candidate.",
            cancellationToken);
}
