using System.Text.Json.Nodes;
using Commerce.IntegrationTests.Infrastructure;
using Shouldly;
using Teck.Cloud.Commerce.Contracts;
using Wolverine.Util;
using Xunit;

namespace Commerce.IntegrationTests.Tests;

/// <summary>Proves the published v1 broker envelopes match their persisted outbox rows and replay once.</summary>
/// <param name="keycloak">The shared disposable identity provider.</param>
[Collection(CommerceIntegrationSuite.Name)]
public sealed class CommerceMessagingCompatibilityTests(CommerceKeycloakFixture keycloak)
{
    private const string OrdersMessagingSchema = "orders_messaging";

    private const string LicensingMessagingSchema = "licensing_messages";

    private const string GenerationSnapshotSql =
        "SELECT jsonb_agg(jsonb_build_array(id, desired_revision, license_revision, fence, updated_at) ORDER BY desired_revision)::text " +
        "FROM licensing.license_generations WHERE tenant_id = $1 AND order_id = $2 AND subscription_id = $3 AND is_deleted = false";

    private const string GrantSnapshotSql =
        "SELECT jsonb_agg(jsonb_build_array(id, desired_revision, state, license_revision, source_message_id) ORDER BY desired_revision)::text " +
        "FROM licensing.license_grants WHERE tenant_id = $1 AND order_id = $2 AND subscription_id = $3 AND is_deleted = false";

    private const string ActiveGrantSourceSql =
        "SELECT source_message_id::text FROM licensing.license_grants " +
        "WHERE tenant_id = $1 AND order_id = $2 AND subscription_id = $3 AND desired_revision = $4 AND state = 'active' AND is_deleted = false";

    private const string OrderLicenseSnapshotSql =
        "SELECT jsonb_build_array(\"Revision\", \"DesiredRevision\", \"AppliedDesiredRevision\", \"LicenseState\", \"LicenseRevision\", " +
        "\"LicenseKeyId\", \"LicenseExpiresAt\")::text FROM orders.\"Orders\" WHERE \"Id\" = $1";

    private const string AppliedRevisionSql =
        "SELECT \"AppliedDesiredRevision\" FROM orders.\"Orders\" WHERE \"Id\" = $1";

    /// <summary>
    /// Activates a real order, captures both v1 events from broker and outbox, replays each captured
    /// form, and proves the durable inbox and business state remain single and unchanged.
    /// </summary>
    /// <returns>The compatibility assertion task.</returns>
    [Fact]
    public async Task ActivationPreservesBrokerAndOutboxEnvelopesAcrossIdempotentReplay()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var stack = await keycloak.StackAsync(cancellationToken).ConfigureAwait(true);
        var customerToken = (await keycloak.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true)).AccessToken;
        var staffToken = await keycloak.StaffTokenAsync(keycloak.StaffFull, cancellationToken).ConfigureAwait(true);
        using var orders = new CommerceHttp(stack.OrdersHttpAddress);
        var capture = await CommerceMessageCapture.StartAsync(stack, cancellationToken).ConfigureAwait(true);
        try
        {
            var checkout = await ActivateDirectAsync(
                stack,
                orders,
                keycloak,
                customerToken,
                staffToken,
                cancellationToken).ConfigureAwait(true);
            var desiredRevision = await CommerceFlow.DesiredRevisionAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
            desiredRevision.ShouldBeGreaterThan(0u);
            var tenantId = keycloak.CustomerA.TenantId;

            var desired = await AwaitEventAsync(
                capture,
                orders: true,
                capture.DesiredQueue,
                CommerceMessaging.LicenseDesired,
                typeof(LicenseDesiredEvent),
                tenantId,
                checkout,
                desiredRevision,
                requiredState: null,
                cancellationToken).ConfigureAwait(true);
            var state = await AwaitEventAsync(
                capture,
                orders: false,
                capture.StateQueue,
                CommerceMessaging.LicenseState,
                typeof(LicenseStateEvent),
                tenantId,
                checkout,
                desiredRevision,
                CommerceMessaging.ActiveState,
                cancellationToken).ConfigureAwait(true);

            AssertWireMatchesOutbox(desired, typeof(LicenseDesiredEvent), tenantId, CommerceMessaging.LicenseDesired);
            AssertWireMatchesOutbox(state, typeof(LicenseStateEvent), tenantId, CommerceMessaging.LicenseState);

            await AssertDesiredReplayAsync(stack, capture, desired, tenantId, checkout, desiredRevision, cancellationToken).ConfigureAwait(true);
            await AssertStateReplayAsync(stack, capture, state, tenantId, checkout, desiredRevision, cancellationToken).ConfigureAwait(true);
        }
        finally
        {
            await capture.DisposeAsync().ConfigureAwait(true);
        }
    }

    private static async Task<Checkout> ActivateDirectAsync(
        CommerceStack stack,
        CommerceHttp orders,
        CommerceKeycloakFixture keycloak,
        string customerToken,
        string staffToken,
        CancellationToken cancellationToken)
    {
        var customerDelegated = await CommerceFlow.CustomerOrdersTokenAsync(
            keycloak,
            customerToken,
            keycloak.TenantOneAlias,
            cancellationToken).ConfigureAwait(false);
        var staffDelegated = await CommerceFlow.AdminOrdersTokenAsync(keycloak, staffToken, cancellationToken).ConfigureAwait(false);
        var checkout = await CommerceFlow.CreatePayableOrderAsync(
            stack,
            orders,
            customerDelegated,
            CommerceTestConfiguration.SharedOfferId,
            [],
            cancellationToken).ConfigureAwait(false);
        stack.Stripe.MarkPaid(checkout.OrderId, stack.Stripe.Now.AddMonths(1));
        var paidEvent = "evt_active_" + checkout.OrderId.ToString("N");
        await CommerceFlow.WebhookAsync(stack, paidEvent, "checkout.session.completed", checkout.OrderId, "checkout.session", cancellationToken).ConfigureAwait(false);
        await CommerceFlow.WaitReceiptCompletedAsync(stack, paidEvent, cancellationToken).ConfigureAwait(false);
        await CommerceFlow.WaitPaymentAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(false);
        _ = await CommerceFlow.ApproveAsync(
            stack,
            orders,
            staffDelegated,
            keycloak.CustomerA.TenantId,
            checkout.OrderId,
            "fixture-active-approval",
            cancellationToken).ConfigureAwait(false);
        _ = await CommerceFlow.RecordEvidenceAsync(
            stack,
            orders,
            staffDelegated,
            keycloak.CustomerA.TenantId,
            checkout.OrderId,
            checkout.SubscriptionId,
            "shared",
            "fixture-active-evidence-" + checkout.OrderId.ToString("N"),
            cancellationToken).ConfigureAwait(false);
        await stack.RestartOrdersAsync(cancellationToken).ConfigureAwait(false);
        _ = await CommerceFlow.WaitActiveAsync(
            stack,
            orders,
            orders,
            customerDelegated,
            staffDelegated,
            keycloak.CustomerA.TenantId,
            checkout.OrderId,
            cancellationToken).ConfigureAwait(false);
        return checkout;
    }

    private static async Task<ObservedEvent> AwaitEventAsync(
        CommerceMessageCapture capture,
        bool orders,
        string queue,
        string exchange,
        Type messageType,
        Guid tenantId,
        Checkout checkout,
        uint desiredRevision,
        string? requiredState,
        CancellationToken cancellationToken)
    {
        await BoundedWait.UntilAsync(
            async probe => await capture.HasMessagesAsync(queue, probe).ConfigureAwait(false)
                && (await capture.ReadOutboxAsync(orders, messageType.ToMessageTypeName(), probe).ConfigureAwait(false)).Count > 0,
            TimeSpan.FromSeconds(60),
            $"The {messageType.Name} broker capture or persisted outbox mirror stayed empty.",
            cancellationToken).ConfigureAwait(true);
        var broker = await capture.DrainBrokerAsync(queue, exchange, cancellationToken).ConfigureAwait(true);
        var outbox = await capture.ReadOutboxAsync(orders, messageType.ToMessageTypeName(), cancellationToken).ConfigureAwait(true);
        var candidates = broker
            .Select(message => (Message: message, Payload: ParsePayload(message)))
            .Where(item => PayloadGuid(item.Payload, "tenantId") == tenantId
                && PayloadGuid(item.Payload, "orderId") == checkout.OrderId
                && PayloadGuid(item.Payload, "subscriptionId") == checkout.SubscriptionId
                && PayloadUInt(item.Payload, "revision") == desiredRevision
                && MatchesState(item.Payload, requiredState))
            .GroupBy(item => item.Message.EnvelopeId)
            .Select(group => group.First())
            .ToArray();
        candidates.ShouldNotBeEmpty($"No {messageType.Name} envelope for desired revision {desiredRevision} was captured.");
        var outboxById = outbox
            .GroupBy(envelope => envelope.Envelope.Id)
            .ToDictionary(group => group.Key, group => group.First());
        return candidates
            .Where(candidate => outboxById.ContainsKey(candidate.Message.EnvelopeId))
            .Select(candidate => new ObservedEvent(candidate.Message, outboxById[candidate.Message.EnvelopeId]))
            .FirstOrDefault()
            ?? throw new InvalidOperationException(
                $"No {messageType.Name} broker envelope for desired revision {desiredRevision} has a matching persisted outbox row.");
    }

    private static void AssertWireMatchesOutbox(ObservedEvent observed, Type messageType, Guid tenantId, string exchange)
    {
        var payload = ParsePayload(observed.Broker);
        observed.Broker.Exchange.ShouldBe(exchange);
        observed.Broker.MessageType.ShouldBe(messageType.ToMessageTypeName());
        observed.Broker.ContentType.ShouldBe("application/json");
        observed.Broker.TenantId.ShouldBe(tenantId.ToString("D"));
        observed.Broker.EnvelopeId.ShouldBe(observed.Outbox.Envelope.Id);
        observed.Outbox.MessageType.ShouldBe(messageType.ToMessageTypeName());
        observed.Outbox.Envelope.MessageType.ShouldBe(messageType.ToMessageTypeName());
        observed.Outbox.Envelope.ContentType.ShouldBe("application/json");
        observed.Outbox.Envelope.TenantId.ShouldBe(tenantId.ToString("D"));
        var persistedPayload = observed.Outbox.Envelope.Data.ShouldNotBeNull();
        observed.Broker.Body.AsSpan().SequenceEqual(persistedPayload).ShouldBeTrue(
            "The broker bytes must be exactly the payload persisted in the outbox envelope.");
        PayloadGuid(payload, "messageId").ShouldNotBe(Guid.Empty);
        PayloadGuid(payload, "tenantId").ShouldBe(tenantId);
        PayloadGuid(payload, "orderId").ShouldNotBe(Guid.Empty);
        PayloadGuid(payload, "subscriptionId").ShouldNotBe(Guid.Empty);
    }

    private static async Task AssertDesiredReplayAsync(
        CommerceStack stack,
        CommerceMessageCapture capture,
        ObservedEvent observed,
        Guid tenantId,
        Checkout checkout,
        uint desiredRevision,
        CancellationToken cancellationToken)
    {
        var connection = stack.Postgres.Licensing.ConnectionString;
        var generationBefore = await Db.TextAsync(connection, GenerationSnapshotSql, cancellationToken, tenantId.ToString("D"), checkout.OrderId, checkout.SubscriptionId).ConfigureAwait(true);
        var grantsBefore = await Db.TextAsync(connection, GrantSnapshotSql, cancellationToken, tenantId.ToString("D"), checkout.OrderId, checkout.SubscriptionId).ConfigureAwait(true);
        generationBefore.ShouldNotBeNullOrWhiteSpace();
        grantsBefore.ShouldNotBeNullOrWhiteSpace();
        var inboxBefore = await InboxCountAsync(stack, LicensingMessagingSchema, observed.Broker.EnvelopeId, cancellationToken).ConfigureAwait(true);
        inboxBefore.ShouldBe(1);
        var payloadMessageId = PayloadGuid(ParsePayload(observed.Broker), "messageId");
        var storedSource = await Db.TextAsync(
            connection,
            ActiveGrantSourceSql,
            cancellationToken,
            tenantId.ToString("D"),
            checkout.OrderId,
            checkout.SubscriptionId,
            (long)desiredRevision).ConfigureAwait(true);
        storedSource.ShouldBe(payloadMessageId.ToString("D"));

        var duplicates = DuplicateCount(stack.LicensingLogs.AllMessages(), observed.Broker.EnvelopeId);
        await capture.ReplayBrokerAsync(observed.Broker, cancellationToken).ConfigureAwait(true);
        await WaitForDuplicateAsync(stack.LicensingLogs, observed.Broker.EnvelopeId, duplicates + 1, cancellationToken).ConfigureAwait(true);
        await capture.ReplayOutboxAsync(observed.Outbox, tenantId, CommerceMessaging.LicenseDesired, cancellationToken).ConfigureAwait(true);
        await WaitForDuplicateAsync(stack.LicensingLogs, observed.Broker.EnvelopeId, duplicates + 2, cancellationToken).ConfigureAwait(true);

        var generationAfter = await Db.TextAsync(connection, GenerationSnapshotSql, cancellationToken, tenantId.ToString("D"), checkout.OrderId, checkout.SubscriptionId).ConfigureAwait(true);
        var grantsAfter = await Db.TextAsync(connection, GrantSnapshotSql, cancellationToken, tenantId.ToString("D"), checkout.OrderId, checkout.SubscriptionId).ConfigureAwait(true);
        generationAfter.ShouldBe(generationBefore);
        grantsAfter.ShouldBe(grantsBefore);
        var inboxAfter = await InboxCountAsync(stack, LicensingMessagingSchema, observed.Broker.EnvelopeId, cancellationToken).ConfigureAwait(true);
        inboxAfter.ShouldBe(1);
    }

    private static async Task AssertStateReplayAsync(
        CommerceStack stack,
        CommerceMessageCapture capture,
        ObservedEvent observed,
        Guid tenantId,
        Checkout checkout,
        uint desiredRevision,
        CancellationToken cancellationToken)
    {
        var ordersConnection = stack.Postgres.Orders.ConnectionString;
        var snapshotBefore = await Db.TextAsync(ordersConnection, OrderLicenseSnapshotSql, cancellationToken, checkout.OrderId).ConfigureAwait(true);
        snapshotBefore.ShouldNotBeNullOrWhiteSpace();
        var applied = await Db.ScalarAsync(ordersConnection, AppliedRevisionSql, cancellationToken, checkout.OrderId).ConfigureAwait(true);
        applied.ShouldBe(desiredRevision);
        var inboxBefore = await InboxCountAsync(stack, OrdersMessagingSchema, observed.Broker.EnvelopeId, cancellationToken).ConfigureAwait(true);
        inboxBefore.ShouldBe(1);

        var duplicates = DuplicateCount(stack.OrdersLogs.AllMessages(), observed.Broker.EnvelopeId);
        await capture.ReplayBrokerAsync(observed.Broker, cancellationToken).ConfigureAwait(true);
        await WaitForDuplicateAsync(stack.OrdersLogs, observed.Broker.EnvelopeId, duplicates + 1, cancellationToken).ConfigureAwait(true);
        await capture.ReplayOutboxAsync(observed.Outbox, tenantId, CommerceMessaging.LicenseState, cancellationToken).ConfigureAwait(true);
        await WaitForDuplicateAsync(stack.OrdersLogs, observed.Broker.EnvelopeId, duplicates + 2, cancellationToken).ConfigureAwait(true);

        var snapshotAfter = await Db.TextAsync(ordersConnection, OrderLicenseSnapshotSql, cancellationToken, checkout.OrderId).ConfigureAwait(true);
        snapshotAfter.ShouldBe(snapshotBefore);
        var inboxAfter = await InboxCountAsync(stack, OrdersMessagingSchema, observed.Broker.EnvelopeId, cancellationToken).ConfigureAwait(true);
        inboxAfter.ShouldBe(1);
    }

    private static Task<long> InboxCountAsync(CommerceStack stack, string schema, Guid envelopeId, CancellationToken cancellationToken) =>
        Db.ScalarAsync(
            string.Equals(schema, OrdersMessagingSchema, StringComparison.Ordinal) ? stack.Postgres.Orders.ConnectionString : stack.Postgres.Licensing.ConnectionString,
            $"SELECT count(*) FROM {schema}.wolverine_incoming_envelopes WHERE id = $1",
            cancellationToken,
            envelopeId);

    private static Task WaitForDuplicateAsync(HostLogCapture logs, Guid envelopeId, int expected, CancellationToken cancellationToken) =>
        BoundedWait.UntilAsync(
            _ => Task.FromResult(DuplicateCount(logs.AllMessages(), envelopeId) >= expected),
            TimeSpan.FromSeconds(30),
            $"The inbox did not discard the replayed duplicate envelope {envelopeId}.",
            cancellationToken);

    private static int DuplicateCount(IReadOnlyList<string> messages, Guid envelopeId)
    {
        var marker = "Discarding a duplicate delivery of envelope " + envelopeId.ToString("D");
        return messages.Count(message => message.Contains(marker, StringComparison.OrdinalIgnoreCase));
    }

    private static JsonObject ParsePayload(CapturedBrokerMessage message) =>
        JsonNode.Parse(message.Body.AsSpan())?.AsObject()
            ?? throw new InvalidOperationException("A captured broker envelope has no JSON object payload.");

    private static bool MatchesState(JsonObject payload, string? requiredState) =>
        requiredState is null
            ? payload["enabled"]?.GetValue<bool>() == true
            : string.Equals(payload["state"]?.GetValue<string>(), requiredState, StringComparison.Ordinal);

    private static Guid PayloadGuid(JsonObject payload, string name) =>
        Guid.Parse(payload[name]?.GetValue<string>() ?? throw new InvalidOperationException($"The event payload has no {name}."));

    private static uint PayloadUInt(JsonObject payload, string name) =>
        payload[name]?.GetValue<uint>() ?? throw new InvalidOperationException($"The event payload has no {name}.");

    private sealed record ObservedEvent(CapturedBrokerMessage Broker, PersistedOutboxEnvelope Outbox);
}
