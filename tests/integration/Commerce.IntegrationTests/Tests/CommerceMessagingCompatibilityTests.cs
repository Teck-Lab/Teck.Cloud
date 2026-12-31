using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Commerce.IntegrationTests.Infrastructure;
using RabbitMQ.Client;
using SharedKernel.Infrastructure.MultiTenancy;
using Shouldly;
using Teck.Cloud.Commerce.Contracts;
using Wolverine.Util;
using Xunit;

namespace Commerce.IntegrationTests.Tests;

/// <summary>Proves the candidate consumes original v1 JSON broker envelopes after an unchanged-store restart.</summary>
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

    private const string ActiveGrantRevisionSql =
        "SELECT license_revision FROM licensing.license_grants " +
        "WHERE tenant_id = $1 AND order_id = $2 AND subscription_id = $3 AND desired_revision = $4 AND state = 'active' AND is_deleted = false";

    private const string ActiveGrantCountSql =
        "SELECT count(*) FROM licensing.license_grants " +
        "WHERE tenant_id = $1 AND order_id = $2 AND subscription_id = $3 AND state = 'active' AND is_deleted = false";

    private const string GenerationCountSql =
        "SELECT count(*) FROM licensing.license_generations " +
        "WHERE tenant_id = $1 AND order_id = $2 AND subscription_id = $3 AND is_deleted = false";

    private const string OrderLicenseSnapshotSql =
        "SELECT jsonb_build_array(\"Revision\", \"DesiredRevision\", \"AppliedDesiredRevision\", \"LicenseState\", \"LicenseRevision\", " +
        "\"LicenseKeyId\", \"LicenseExpiresAt\")::text FROM orders.\"Orders\" WHERE \"Id\" = $1";

    private const string AppliedRevisionSql =
        "SELECT \"AppliedDesiredRevision\" FROM orders.\"Orders\" WHERE \"Id\" = $1";

    private const string DesiredRevisionSql =
        "SELECT \"DesiredRevision\" FROM orders.\"Orders\" WHERE \"Id\" = $1";

    private const string DesiredEnabledSql =
        "SELECT \"DesiredEnabled\" FROM orders.\"Orders\" WHERE \"Id\" = $1";

    private const string DesiredNotAfterSql =
        "SELECT \"DesiredNotAfter\" FROM orders.\"Orders\" WHERE \"Id\" = $1";

    private const string OrdersOutboxByIdSql =
        "SELECT count(*) FROM orders_messaging.wolverine_outgoing_envelopes WHERE id = ANY($1)";

    private const string LicensingOutboxByIdSql =
        "SELECT count(*) FROM licensing_messages.wolverine_outgoing_envelopes WHERE id = ANY($1)";

    /// <summary>
    /// Activates an order, then publishes a new enabled v1 generation while Licensing is stopped and
    /// Orders is stopped before Licensing restarts. The candidate must consume the original broker
    /// envelopes (not a post-consumption replay), keep their envelope identities, commit one durable
    /// effect and publish no second copy of the same message.
    /// </summary>
    /// <returns>The compatibility assertion task.</returns>
    [Fact]
    public async Task OriginalBaselineJsonEnvelopesSurviveRestartAndConsumeOnce()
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
            var initialRevision = await CommerceFlow.DesiredRevisionAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
            initialRevision.ShouldBeGreaterThan(0u);
            var tenantId = keycloak.CustomerA.TenantId;
            var (desired, desiredRevision, desiredMessageId) = await ProduceOriginalDesiredAsync(
                stack,
                capture,
                checkout,
                tenantId,
                initialRevision,
                cancellationToken).ConfigureAwait(true);
            var state = await ConsumeOriginalDesiredAsync(
                stack,
                capture,
                checkout,
                tenantId,
                desiredRevision,
                desired.Broker.EnvelopeId,
                cancellationToken).ConfigureAwait(true);
            var customerDelegated = new HttpBearer(ct => CommerceFlow.CustomerOrdersTokenAsync(keycloak, customerToken, keycloak.TenantOneAlias, ct));
            var staffDelegated = new HttpBearer(ct => CommerceFlow.AdminOrdersTokenAsync(keycloak, staffToken, ct));
            var run = new OriginalRun(
                checkout,
                tenantId,
                desiredRevision,
                desiredMessageId,
                desired,
                state,
                customerDelegated,
                staffDelegated);
            await ApplyAndAssertOriginalStateAsync(stack, capture, orders, run, cancellationToken).ConfigureAwait(true);
            await AssertFixtureTransportBindingAsync(stack, run, customerToken, cancellationToken).ConfigureAwait(true);
        }
        finally
        {
            await RestoreStackAsync(stack, capture).ConfigureAwait(true);
        }
    }

    /// <summary>Poison, inactive-tenant, transient and replay facts keep durable broker outcomes exact.</summary>
    /// <returns>The durable consumer-boundary assertion task.</returns>
#pragma warning disable MA0051 // The isolated broker scenario shares one controllable directory and one committed order.
    [Fact]
    public async Task BrokerValidationRetriesAndDeadLettersPreserveCommittedFacts()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var directory = new ControllableTenantDirectory();
        await using var stack = await CommerceStack.StartAsync(
            keycloak,
            cancellationToken,
            tenantDirectoryOverride: directory).ConfigureAwait(true);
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
            var tenantId = keycloak.CustomerA.TenantId;
            var desiredRevision = await CommerceFlow.DesiredRevisionAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
            var state = await CaptureMatchingEventAsync(
                capture,
                orders: false,
                capture.StateQueue,
                CommerceMessaging.LicenseState,
                typeof(LicenseStateEvent),
                payload => PayloadGuid(payload, "tenantId") == tenantId
                    && PayloadGuid(payload, "orderId") == checkout.OrderId
                    && PayloadUInt(payload, "desiredRevision") == desiredRevision
                    && string.Equals(payload["state"]?.GetValue<string>(), CommerceMessaging.ActiveState, StringComparison.Ordinal),
                "The fixture active state envelope was not captured.",
                cancellationToken).ConfigureAwait(true);
            var template = ParsePayload(state.Broker);
            await WaitOrdersOutboxEmptyAsync(stack, cancellationToken).ConfigureAwait(true);
            var baselineOutboxCount = await capture.CountOutboxAsync(orders: true, cancellationToken).ConfigureAwait(true);
            var baselineSnapshot = await OrderSnapshotAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
            var baselineDirectoryCalls = directory.Calls(tenantId);
            var tenantTwoCalls = directory.Calls(keycloak.TenantTwoId);

            // 1. Malformed but decodable payload: validator rejects before handler reads or writes.
            var malformedPayload = template.DeepClone().AsObject();
            malformedPayload["messageId"] = Guid.NewGuid().ToString("D");
            malformedPayload["state"] = "malformed-secret-state-marker";
            var malformedId = PayloadGuid(malformedPayload, "messageId");
            var readsBeforeMalformed = stack.OrdersStoreReads.Sequence;
            await PublishStateAsync(stack, malformedId, tenantId, malformedPayload, cancellationToken).ConfigureAwait(true);
            var malformedRow = await WaitDeadLetterRowAsync(stack, malformedId, cancellationToken).ConfigureAwait(true);
            AssertDeadLetterRow(malformedRow, malformedId, "FluentValidation.ValidationException", tenantId, checkout.OrderId, "malformed-secret-state-marker");
            directory.Calls(tenantId).ShouldBe(baselineDirectoryCalls + 1);
            stack.OrdersStoreReads.CorrelatedReads(readsBeforeMalformed, checkout.OrderId, CommerceStoreReadObserver.OrdersTable).ShouldBeEmpty();
            (await OrderSnapshotAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true)).ShouldBe(baselineSnapshot);
            await AssertNoNewOrdersOutboxAsync(stack, capture, baselineOutboxCount, "malformed license-state delivery", cancellationToken).ConfigureAwait(true);
            var tenantOneCallsAfterMalformed = directory.Calls(tenantId);

            // 2. Inactive tenant is permanent: one attempt, no loop, no handler read or write.
            directory.SetInactive(keycloak.TenantTwoId);
            var inactivePayload = template.DeepClone().AsObject();
            inactivePayload["messageId"] = Guid.NewGuid().ToString("D");
            inactivePayload["tenantId"] = keycloak.TenantTwoId.ToString("D");
            var inactiveId = PayloadGuid(inactivePayload, "messageId");
            var readsBeforeInactive = stack.OrdersStoreReads.Sequence;
            await PublishStateAsync(stack, inactiveId, keycloak.TenantTwoId, inactivePayload, cancellationToken).ConfigureAwait(true);
            var inactiveRow = await WaitDeadLetterRowAsync(stack, inactiveId, cancellationToken).ConfigureAwait(true);
            AssertDeadLetterRow(
                inactiveRow,
                inactiveId,
                "SharedKernel.Infrastructure.Messaging.TenantMessageScopeException",
                keycloak.TenantTwoId,
                checkout.OrderId);
            directory.Calls(keycloak.TenantTwoId).ShouldBe(tenantTwoCalls + 1);
            stack.OrdersStoreReads.CorrelatedReads(readsBeforeInactive, checkout.OrderId, CommerceStoreReadObserver.OrdersTable).ShouldBeEmpty();
            (await OrderSnapshotAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true)).ShouldBe(baselineSnapshot);

            // 3. Mismatched envelope tenant is permanent before directory or business work.
            var mismatchPayload = template.DeepClone().AsObject();
            mismatchPayload["messageId"] = Guid.NewGuid().ToString("D");
            mismatchPayload["tenantId"] = keycloak.TenantTwoId.ToString("D");
            var mismatchId = PayloadGuid(mismatchPayload, "messageId");
            var readsBeforeMismatch = stack.OrdersStoreReads.Sequence;
            await PublishStateAsync(stack, mismatchId, tenantId, mismatchPayload, cancellationToken).ConfigureAwait(true);
            var mismatchRow = await WaitDeadLetterRowAsync(stack, mismatchId, cancellationToken).ConfigureAwait(true);
            AssertDeadLetterRow(
                mismatchRow,
                mismatchId,
                "SharedKernel.Infrastructure.Messaging.TenantMessageScopeException",
                keycloak.TenantTwoId,
                checkout.OrderId);
            directory.Calls(tenantId).ShouldBe(tenantOneCallsAfterMalformed);
            directory.Calls(keycloak.TenantTwoId).ShouldBe(tenantTwoCalls + 1);
            stack.OrdersStoreReads.CorrelatedReads(readsBeforeMismatch, checkout.OrderId, CommerceStoreReadObserver.OrdersTable).ShouldBeEmpty();
            (await OrderSnapshotAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true)).ShouldBe(baselineSnapshot);

            // 4. Valid replayed equivalent state is accepted and remains a no-op.
            var replayPayload = template.DeepClone().AsObject();
            replayPayload["messageId"] = Guid.NewGuid().ToString("D");
            var replayId = PayloadGuid(replayPayload, "messageId");
            await PublishStateAsync(stack, replayId, tenantId, replayPayload, cancellationToken).ConfigureAwait(true);
            await WaitInboxHandledAsync(stack, OrdersMessagingSchema, replayId, cancellationToken).ConfigureAwait(true);
            (await OrderSnapshotAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true)).ShouldBe(baselineSnapshot);
            await AssertNoNewOrdersOutboxAsync(stack, capture, baselineOutboxCount, "replayed license-state delivery", cancellationToken).ConfigureAwait(true);
            (await DeadLetterJsonAsync(stack, replayId, cancellationToken).ConfigureAwait(true)).ShouldBeNull();

            // 5. Recognized transient failure recovers after two attempts, with one handler read and no failed-attempt write.
            var currentLicenseRevision = checked((uint)await Db.ScalarAsync(
                stack.Postgres.Orders.ConnectionString,
                """SELECT "LicenseRevision" FROM orders."Orders" WHERE "Id" = $1""",
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true));
            var successPayload = ActivePayloadWithLicenseRevision(template, checkout.OrderId, currentLicenseRevision + 100u);
            var successId = PayloadGuid(successPayload, "messageId");
            directory.FailNext(tenantId, 1, static () => new IOException("fixture-transient-io"));
            var successCallsBefore = directory.Calls(tenantId);
            var readsBeforeSuccess = stack.OrdersStoreReads.Sequence;
            await PublishStateAsync(stack, successId, tenantId, successPayload, cancellationToken).ConfigureAwait(true);
            await BoundedWait.UntilAsync(
                async probe => await Db.ScalarAsync(
                    stack.Postgres.Orders.ConnectionString,
                    """SELECT "LicenseRevision" FROM orders."Orders" WHERE "Id" = $1""",
                    probe,
                    checkout.OrderId).ConfigureAwait(false) == currentLicenseRevision + 100u,
                TimeSpan.FromSeconds(30),
                "Orders did not recover the transient license-state failure.",
                cancellationToken).ConfigureAwait(true);
            directory.Calls(tenantId).ShouldBe(successCallsBefore + 2);
            _ = stack.OrdersStoreReads.CorrelatedReads(readsBeforeSuccess, checkout.OrderId, CommerceStoreReadObserver.OrdersTable).ShouldHaveSingleItem();
            await WaitInboxHandledAsync(stack, OrdersMessagingSchema, successId, cancellationToken).ConfigureAwait(true);
            (await DeadLetterJsonAsync(stack, successId, cancellationToken).ConfigureAwait(true)).ShouldBeNull();
            var snapshotAfterSuccess = await OrderSnapshotAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
            string.Equals(snapshotAfterSuccess, baselineSnapshot, StringComparison.Ordinal).ShouldBeFalse();
            await AssertNoNewOrdersOutboxAsync(stack, capture, baselineOutboxCount, "transient-recovered license-state delivery", cancellationToken).ConfigureAwait(true);

            // 6. Exhausting the bounded transient policy dead-letters after exactly three attempts, with no handler work.
            var exhaustionPayload = ActivePayloadWithLicenseRevision(template, checkout.OrderId, currentLicenseRevision + 100u);
            exhaustionPayload["licenseRevision"] = currentLicenseRevision + 200u;
            var exhaustionId = PayloadGuid(exhaustionPayload, "messageId");
            directory.FailNext(tenantId, 3, static () => new TenantDirectoryUnavailableException("fixture-transient-exhausted"));
            var exhaustionCallsBefore = directory.Calls(tenantId);
            var readsBeforeExhaustion = stack.OrdersStoreReads.Sequence;
            var snapshotBeforeExhaustion = await OrderSnapshotAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
            await PublishStateAsync(stack, exhaustionId, tenantId, exhaustionPayload, cancellationToken).ConfigureAwait(true);
            var exhaustionRow = await WaitDeadLetterRowAsync(stack, exhaustionId, cancellationToken).ConfigureAwait(true);
            AssertDeadLetterRow(
                exhaustionRow,
                exhaustionId,
                "SharedKernel.Infrastructure.MultiTenancy.TenantDirectoryUnavailableException",
                tenantId,
                checkout.OrderId);
            directory.Calls(tenantId).ShouldBe(exhaustionCallsBefore + 3);
            stack.OrdersStoreReads.CorrelatedReads(readsBeforeExhaustion, checkout.OrderId, CommerceStoreReadObserver.OrdersTable).ShouldBeEmpty();
            (await OrderSnapshotAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true)).ShouldBe(snapshotBeforeExhaustion);
            await AssertNoNewOrdersOutboxAsync(stack, capture, baselineOutboxCount, "exhausted transient license-state delivery", cancellationToken).ConfigureAwait(true);

            // The dead letter does not loop when the listener later processes a normal message.
            var sentinelPayload = template.DeepClone().AsObject();
            sentinelPayload["messageId"] = Guid.NewGuid().ToString("D");
            sentinelPayload["licenseRevision"] = currentLicenseRevision + 100u;
            var sentinelId = PayloadGuid(sentinelPayload, "messageId");
            var sentinelCallsBefore = directory.Calls(tenantId);
            await PublishStateAsync(stack, sentinelId, tenantId, sentinelPayload, cancellationToken).ConfigureAwait(true);
            await WaitInboxHandledAsync(stack, OrdersMessagingSchema, sentinelId, cancellationToken).ConfigureAwait(true);
            directory.Calls(tenantId).ShouldBe(sentinelCallsBefore + 1);
            _ = (await DeadLetterJsonAsync(stack, exhaustionId, cancellationToken).ConfigureAwait(true)).ShouldNotBeNull();
            (await OrderSnapshotAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true)).ShouldBe(snapshotBeforeExhaustion);
            await AssertNoNewOrdersOutboxAsync(stack, capture, baselineOutboxCount, "post-dead-letter sentinel license-state delivery", cancellationToken).ConfigureAwait(true);

            // 7. Advance the current generation in durable state; a valid lower-generation fact is accepted and ignored.
            var advancedRevision = checked((uint)await Db.ScalarAsync(
                stack.Postgres.Orders.ConnectionString,
                "UPDATE orders.\"Orders\" SET \"DesiredRevision\" = \"DesiredRevision\" + 1 WHERE \"Id\" = $1 RETURNING \"DesiredRevision\"",
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true));
            advancedRevision.ShouldBe(desiredRevision + 1u);
            var snapshotBeforeLower = await OrderSnapshotAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
            var lowerPayload = template.DeepClone().AsObject();
            lowerPayload["messageId"] = Guid.NewGuid().ToString("D");
            PayloadUInt(lowerPayload, "revision").ShouldBe(desiredRevision);
            PayloadUInt(lowerPayload, "desiredRevision").ShouldBe(desiredRevision);
            var lowerId = PayloadGuid(lowerPayload, "messageId");
            await PublishStateAsync(stack, lowerId, tenantId, lowerPayload, cancellationToken).ConfigureAwait(true);
            await WaitInboxHandledAsync(stack, OrdersMessagingSchema, lowerId, cancellationToken).ConfigureAwait(true);
            (await OrderSnapshotAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true)).ShouldBe(snapshotBeforeLower);
            await AssertNoNewOrdersOutboxAsync(stack, capture, baselineOutboxCount, "lower-generation license-state delivery", cancellationToken).ConfigureAwait(true);
            (await DeadLetterJsonAsync(stack, lowerId, cancellationToken).ConfigureAwait(true)).ShouldBeNull();
        }
        finally
        {
            await capture.DisposeAsync().ConfigureAwait(true);
        }
    }
#pragma warning restore MA0051

    private static JsonObject ActivePayloadWithLicenseRevision(JsonObject template, Guid orderId, uint licenseRevision)
    {
        var payload = template.DeepClone().AsObject();
        payload["messageId"] = Guid.NewGuid().ToString("D");
        payload["orderId"] = orderId.ToString("D");
        payload["licenseRevision"] = licenseRevision;
        return payload;
    }

    private static async Task PublishStateAsync(
        CommerceStack stack,
        Guid envelopeId,
        Guid tenantHeader,
        JsonObject payload,
        CancellationToken cancellationToken)
    {
        var connection = await new ConnectionFactory { Uri = stack.Rabbit.Uri }
            .CreateConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var connectionLifetime = connection.ConfigureAwait(false);
        var channel = await connection.CreateChannelAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        await using var channelLifetime = channel.ConfigureAwait(false);
        var properties = new BasicProperties
        {
            MessageId = envelopeId.ToString("D"),
            ContentType = "application/json",
            Type = typeof(LicenseStateEvent).ToMessageTypeName(),
            Headers = new Dictionary<string, object?>(StringComparer.Ordinal) { ["tenant-id"] = tenantHeader.ToString("D") },
            Persistent = true,
        };
        await channel.BasicPublishAsync(
            string.Empty,
            CommerceMessaging.LicenseState,
            mandatory: true,
            properties,
            JsonSerializer.SerializeToUtf8Bytes(payload),
            cancellationToken).ConfigureAwait(false);
    }

    private static Task WaitOrdersOutboxEmptyAsync(CommerceStack stack, CancellationToken cancellationToken) =>
        BoundedWait.UntilAsync(
            async probe => await Db.ScalarAsync(
                stack.Postgres.Orders.ConnectionString,
                "SELECT count(*) FROM orders_messaging.wolverine_outgoing_envelopes",
                probe).ConfigureAwait(false) == 0,
            TimeSpan.FromSeconds(30),
            "The Orders outbox did not drain before the broker scenario.",
            cancellationToken);

    private static async Task AssertNoNewOrdersOutboxAsync(
        CommerceStack stack,
        CommerceMessageCapture capture,
        long expectedCapturedOutboxCount,
        string because,
        CancellationToken cancellationToken)
    {
        var liveCount = await Db.ScalarAsync(
            stack.Postgres.Orders.ConnectionString,
            "SELECT count(*) FROM orders_messaging.wolverine_outgoing_envelopes",
            cancellationToken).ConfigureAwait(false);
        liveCount.ShouldBe(0, because + " must not leave a pending outbox event.");
        var capturedCount = await capture.CountOutboxAsync(orders: true, cancellationToken).ConfigureAwait(false);
        capturedCount.ShouldBe(expectedCapturedOutboxCount, because + " must not emit a committed outbox event, even after the live outbox drains.");
    }

    private static Task<string?> OrderSnapshotAsync(CommerceStack stack, Guid orderId, CancellationToken cancellationToken) => Db.TextAsync(
        stack.Postgres.Orders.ConnectionString,
        """SELECT to_jsonb(o)::text FROM orders."Orders" AS o WHERE o."Id" = $1""",
        cancellationToken,
        orderId);

    private static async Task<string> WaitDeadLetterRowAsync(CommerceStack stack, Guid envelopeId, CancellationToken cancellationToken)
    {
        string? row = null;
        await BoundedWait.UntilAsync(
            async probe =>
            {
                row = await DeadLetterJsonAsync(stack, envelopeId, probe).ConfigureAwait(false);
                return row is not null;
            },
            TimeSpan.FromSeconds(30),
            "The broker delivery did not reach the durable Orders dead-letter store: " + envelopeId.ToString("D"),
            cancellationToken).ConfigureAwait(false);
        return row ?? throw new InvalidOperationException("The dead-letter row disappeared before assertion.");
    }

    private static Task<string?> DeadLetterJsonAsync(CommerceStack stack, Guid envelopeId, CancellationToken cancellationToken)
    {
        const string query =
            "SELECT jsonb_build_object(" +
            "'id', id, 'message_type', message_type, 'source', source, 'exception_type', exception_type, " +
            "'exception_message', exception_message, 'body_text', encode(body, 'escape'))::text " +
            "FROM orders_messaging.wolverine_dead_letters WHERE id = $1";
        return Db.TextAsync(stack.Postgres.Orders.ConnectionString, query, cancellationToken, envelopeId);
    }

    private static void AssertDeadLetterRow(
        string row,
        Guid envelopeId,
        string exceptionType,
        Guid? tenantId = null,
        Guid? orderId = null,
        string? forbiddenPayloadMarker = null)
    {
        using var document = JsonDocument.Parse(row);
        var root = document.RootElement;
        root.GetProperty("id").GetGuid().ShouldBe(envelopeId);
        root.GetProperty("message_type").GetString().ShouldBe(typeof(LicenseStateEvent).ToMessageTypeName());
        var source = root.GetProperty("source").GetString() ?? string.Empty;
        source.ShouldNotContain("fixture-", Case.Sensitive);
        root.GetProperty("exception_type").GetString().ShouldBe(exceptionType);
        var exceptionMessage = root.GetProperty("exception_message").GetString() ?? string.Empty;
        exceptionMessage.ShouldNotContain("fixture-", Case.Sensitive);
        if (forbiddenPayloadMarker is not null)
        {
            exceptionMessage.ShouldNotContain(forbiddenPayloadMarker, Case.Sensitive);
        }

        var bodyText = root.GetProperty("body_text").GetString() ?? string.Empty;
        bodyText.ShouldNotBeNullOrWhiteSpace();
        if (tenantId is { } tenant)
        {
            bodyText.ShouldContain(tenant.ToString("D"), Case.Insensitive);
        }

        if (orderId is { } order)
        {
            bodyText.ShouldContain(order.ToString("D"), Case.Insensitive);
        }
    }

    private static async Task RestoreStackAsync(CommerceStack stack, CommerceMessageCapture capture)
    {
        try
        {
            if (!stack.Licensing.IsRunning)
            {
                await stack.Licensing.StartAsync(CancellationToken.None).ConfigureAwait(false);
            }

            if (!stack.Orders.IsRunning)
            {
                await stack.Orders.StartAsync(CancellationToken.None).ConfigureAwait(false);
            }
        }
        finally
        {
            await capture.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static async Task AssertFixtureTransportBindingAsync(
        CommerceStack stack,
        OriginalRun run,
        string customerToken,
        CancellationToken cancellationToken)
    {
        using var edge = new CommerceHttp(stack.CustomerGatewayAddress);
        var order = await CommerceFlow.CustomerOrderAsync(edge, customerToken, run.Checkout.OrderId, cancellationToken).ConfigureAwait(true);
        order["orderId"]!.GetValue<Guid>().ShouldBe(run.Checkout.OrderId);
        order["subscriptionId"]!.GetValue<Guid>().ShouldBe(run.Checkout.SubscriptionId);
        var license = order["license"]!.AsObject()["document"]!.GetValue<string>();
        var verified = await CommerceFlow.VerifyAsync(stack, license, run.TenantId, run.Checkout.SubscriptionId, cancellationToken).ConfigureAwait(true);
        verified.Valid.ShouldBeTrue();
        verified.Claims.TenantId.ShouldBe(run.TenantId.ToString("D"));
        verified.Claims.OrderId.ShouldBe(run.Checkout.OrderId.ToString("D"));
        verified.Claims.SubscriptionId.ShouldBe(run.Checkout.SubscriptionId.ToString("D"));
        foreach (var delivery in new[] { run.Desired, run.State })
        {
            var body = ParsePayload(delivery.Broker);
            PayloadGuid(body, "tenantId").ShouldBe(run.TenantId);
            PayloadGuid(body, "orderId").ShouldBe(run.Checkout.OrderId);
            PayloadGuid(body, "subscriptionId").ShouldBe(run.Checkout.SubscriptionId);
        }
    }

    private static async Task ApplyAndAssertOriginalStateAsync(
        CommerceStack stack,
        CommerceMessageCapture capture,
        CommerceHttp orders,
        OriginalRun run,
        CancellationToken cancellationToken)
    {
        var desiredNotAfter = DateTimeOffset.Parse(
            ParsePayload(run.Desired.Broker)["notAfter"]!.GetValue<string>(),
            CultureInfo.InvariantCulture);
        var statePayload = ParsePayload(run.State.Broker);
        var stateNotAfter = DateTimeOffset.Parse(statePayload["expiresAt"]!.GetValue<string>(), CultureInfo.InvariantCulture);
        Math.Abs((stateNotAfter - desiredNotAfter).TotalSeconds).ShouldBeLessThan(5);

        await stack.StartOrdersAsync(cancellationToken).ConfigureAwait(false);
        await WaitInboxHandledAsync(stack, OrdersMessagingSchema, run.State.Broker.EnvelopeId, cancellationToken).ConfigureAwait(false);
        _ = await CommerceFlow.WaitActiveAsync(
            stack,
            orders,
            orders,
            run.CustomerDelegated,
            run.StaffDelegated,
            run.TenantId,
            run.Checkout.OrderId,
            cancellationToken).ConfigureAwait(false);

        await AssertDurableEffectsAsync(
            stack,
            run.Checkout,
            run.TenantId,
            run.DesiredRevision,
            run.DesiredMessageId,
            statePayload,
            cancellationToken).ConfigureAwait(false);
        await AssertNoRepublishAsync(
            stack,
            capture,
            [run.Desired.Broker.EnvelopeId, run.State.Broker.EnvelopeId],
            cancellationToken).ConfigureAwait(false);

        // Duplicate replay is supplementary idempotency evidence; it is not the compatibility proof.
        await AssertDesiredReplayAsync(stack, capture, run.Desired, run.TenantId, run.Checkout, run.DesiredRevision, cancellationToken).ConfigureAwait(false);
        await AssertStateReplayAsync(stack, capture, run.State, run.TenantId, run.Checkout, run.DesiredRevision, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<(ObservedEvent Desired, uint Revision, Guid MessageId)> ProduceOriginalDesiredAsync(
        CommerceStack stack,
        CommerceMessageCapture capture,
        Checkout checkout,
        Guid tenantId,
        uint initialRevision,
        CancellationToken cancellationToken)
    {
        // Keep Licensing down: the provider-paid extension records a new enabled desired
        // generation in the Orders outbox that cannot be consumed yet.
        await stack.Licensing.StopAsync(cancellationToken).ConfigureAwait(false);
        var proofEnd = await Db.TimestampAsync(
            stack.Postgres.Orders.ConnectionString,
            DesiredNotAfterSql,
            cancellationToken,
            checkout.OrderId).ConfigureAwait(false);
        _ = proofEnd.ShouldNotBeNull("The active order must carry its current desired expiry.");
        var extensionEnd = proofEnd.Value - TimeSpan.FromMinutes(1);
        extensionEnd.ShouldBeGreaterThan(DateTimeOffset.UtcNow.AddMinutes(2));
        stack.Stripe.MarkPaid(checkout.OrderId, extensionEnd);
        var extensionEvent = "evt_extension_" + checkout.OrderId.ToString("N");
        await CommerceFlow.WebhookAsync(
            stack,
            extensionEvent,
            "checkout.session.completed",
            checkout.OrderId,
            "checkout.session",
            cancellationToken).ConfigureAwait(false);
        await CommerceFlow.WaitReceiptCompletedAsync(stack, extensionEvent, cancellationToken).ConfigureAwait(false);
        var desiredRevision = await WaitForEnabledDesiredRevisionAboveAsync(
            stack,
            checkout.OrderId,
            initialRevision,
            cancellationToken).ConfigureAwait(false);
        var desired = await CaptureMatchingEventAsync(
            capture,
            orders: true,
            capture.DesiredQueue,
            CommerceMessaging.LicenseDesired,
            typeof(LicenseDesiredEvent),
            payload => PayloadGuid(payload, "tenantId") == tenantId
                && PayloadGuid(payload, "orderId") == checkout.OrderId
                && PayloadGuid(payload, "subscriptionId") == checkout.SubscriptionId
                && PayloadUInt(payload, "revision") == desiredRevision
                && payload["enabled"]?.GetValue<bool>() == true,
            "The original enabled v1 desired envelope was not published.",
            cancellationToken).ConfigureAwait(false);
        AssertWireMatchesOutbox(desired, typeof(LicenseDesiredEvent), tenantId, CommerceMessaging.LicenseDesired);
        var payload = ParsePayload(desired.Broker);
        PayloadUInt(payload, "revision").ShouldBe(desiredRevision);
        payload["enabled"]!.GetValue<bool>().ShouldBeTrue();
        var notAfter = DateTimeOffset.Parse(payload["notAfter"]!.GetValue<string>(), CultureInfo.InvariantCulture);
        Math.Abs((notAfter - extensionEnd).TotalSeconds).ShouldBeLessThan(5);
        await AssertUnconsumedAsync(stack, LicensingMessagingSchema, desired.Broker.EnvelopeId, cancellationToken).ConfigureAwait(false);
        return (desired, desiredRevision, PayloadGuid(payload, "messageId"));
    }

    private static async Task<ObservedEvent> ConsumeOriginalDesiredAsync(
        CommerceStack stack,
        CommerceMessageCapture capture,
        Checkout checkout,
        Guid tenantId,
        uint desiredRevision,
        Guid desiredEnvelopeId,
        CancellationToken cancellationToken)
    {
        // Orders stops before Licensing restarts, so the original state envelopes stay queued.
        await stack.StopOrdersAsync(cancellationToken).ConfigureAwait(false);
        await stack.Licensing.StartAsync(cancellationToken).ConfigureAwait(false);
        await WaitInboxHandledAsync(stack, LicensingMessagingSchema, desiredEnvelopeId, cancellationToken).ConfigureAwait(false);
        var state = await CaptureMatchingEventAsync(
            capture,
            orders: false,
            capture.StateQueue,
            CommerceMessaging.LicenseState,
            typeof(LicenseStateEvent),
            payload => PayloadGuid(payload, "tenantId") == tenantId
                && PayloadGuid(payload, "orderId") == checkout.OrderId
                && PayloadGuid(payload, "subscriptionId") == checkout.SubscriptionId
                && PayloadUInt(payload, "desiredRevision") == desiredRevision
                && string.Equals(payload["state"]?.GetValue<string>(), CommerceMessaging.ActiveState, StringComparison.Ordinal),
            "The original active v1 state envelope was not published.",
            cancellationToken).ConfigureAwait(false);
        AssertWireMatchesOutbox(state, typeof(LicenseStateEvent), tenantId, CommerceMessaging.LicenseState);
        var statePayload = ParsePayload(state.Broker);
        PayloadUInt(statePayload, "revision").ShouldBe(desiredRevision);
        PayloadUInt(statePayload, "desiredRevision").ShouldBe(desiredRevision);
        statePayload["state"]!.GetValue<string>().ShouldBe(CommerceMessaging.ActiveState);
        await AssertUnconsumedAsync(stack, OrdersMessagingSchema, state.Broker.EnvelopeId, cancellationToken).ConfigureAwait(false);
        return state;
    }

    private static async Task<Checkout> ActivateDirectAsync(
        CommerceStack stack,
        CommerceHttp orders,
        CommerceKeycloakFixture keycloak,
        string customerToken,
        string staffToken,
        CancellationToken cancellationToken)
    {
        var customerDelegated = new HttpBearer(ct => CommerceFlow.CustomerOrdersTokenAsync(keycloak, customerToken, keycloak.TenantOneAlias, ct));
        var staffDelegated = new HttpBearer(ct => CommerceFlow.AdminOrdersTokenAsync(keycloak, staffToken, ct));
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

    private static async Task<uint> WaitForEnabledDesiredRevisionAboveAsync(
        CommerceStack stack,
        Guid orderId,
        uint initialRevision,
        CancellationToken cancellationToken)
    {
        uint revision = 0;
        await BoundedWait.UntilAsync(
            async probe =>
            {
                var value = await Db.ScalarAsync(
                    stack.Postgres.Orders.ConnectionString,
                    DesiredRevisionSql,
                    probe,
                    orderId).ConfigureAwait(false);
                revision = value > 0 ? checked((uint)value) : 0u;
                return revision > initialRevision
                    && await Db.ScalarAsync(
                        stack.Postgres.Orders.ConnectionString,
                        DesiredEnabledSql,
                        probe,
                        orderId).ConfigureAwait(false) == 1;
            },
            TimeSpan.FromSeconds(120),
            "The provider extension never committed a new enabled desired generation.",
            cancellationToken).ConfigureAwait(true);
        return revision;
    }

    private static async Task<ObservedEvent> CaptureMatchingEventAsync(
        CommerceMessageCapture capture,
        bool orders,
        string queue,
        string exchange,
        Type messageType,
        Func<JsonObject, bool> predicate,
        string because,
        CancellationToken cancellationToken)
    {
        var drained = new List<CapturedBrokerMessage>();
        ObservedEvent? observed = null;
        await BoundedWait.UntilAsync(
            async probe =>
            {
                drained.AddRange(await capture.DrainBrokerAsync(queue, exchange, probe).ConfigureAwait(false));
                var candidate = drained.FirstOrDefault(message => predicate(ParsePayload(message)));
                if (candidate is null)
                {
                    return false;
                }

                var outbox = await capture.ReadOutboxAsync(orders, messageType.ToMessageTypeName(), probe).ConfigureAwait(false);
                var persisted = outbox.FirstOrDefault(row => row.Envelope.Id == candidate.EnvelopeId);
                if (persisted is null)
                {
                    return false;
                }

                observed = new ObservedEvent(candidate, persisted);
                return true;
            },
            TimeSpan.FromSeconds(60),
            because,
            cancellationToken).ConfigureAwait(true);
        return observed ?? throw new InvalidOperationException(because);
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

    private static async Task AssertDurableEffectsAsync(
        CommerceStack stack,
        Checkout checkout,
        Guid tenantId,
        uint desiredRevision,
        Guid desiredMessageId,
        JsonObject statePayload,
        CancellationToken cancellationToken)
    {
        var ordersConnection = stack.Postgres.Orders.ConnectionString;
        var licensingConnection = stack.Postgres.Licensing.ConnectionString;
        var applied = await Db.ScalarAsync(ordersConnection, AppliedRevisionSql, cancellationToken, checkout.OrderId).ConfigureAwait(true);
        applied.ShouldBe(desiredRevision);
        var snapshot = await Db.TextAsync(ordersConnection, OrderLicenseSnapshotSql, cancellationToken, checkout.OrderId).ConfigureAwait(true);
        snapshot.ShouldNotBeNullOrWhiteSpace();
        var order = JsonNode.Parse(snapshot)!.AsArray();
        order[1]!.GetValue<uint>().ShouldBe(desiredRevision);
        order[2]!.GetValue<uint>().ShouldBe(desiredRevision);
        order[3]!.GetValue<int>().ShouldBe(2);
        var stateRevision = statePayload["licenseRevision"]!.GetValue<uint>();
        order[4]!.GetValue<uint>().ShouldBe(stateRevision);
        order[5]!.GetValue<string>().ShouldBe(statePayload["keyId"]!.GetValue<string>());

        var generationCount = await Db.ScalarAsync(
            licensingConnection,
            GenerationCountSql,
            cancellationToken,
            tenantId.ToString("D"),
            checkout.OrderId,
            checkout.SubscriptionId).ConfigureAwait(true);
        generationCount.ShouldBe(1);
        var source = await Db.TextAsync(
            licensingConnection,
            ActiveGrantSourceSql,
            cancellationToken,
            tenantId.ToString("D"),
            checkout.OrderId,
            checkout.SubscriptionId,
            (long)desiredRevision).ConfigureAwait(true);
        source.ShouldBe(desiredMessageId.ToString("D"));
        var grantRevision = await Db.ScalarAsync(
            licensingConnection,
            ActiveGrantRevisionSql,
            cancellationToken,
            tenantId.ToString("D"),
            checkout.OrderId,
            checkout.SubscriptionId,
            (long)desiredRevision).ConfigureAwait(true);
        grantRevision.ShouldBe(stateRevision);
        var activeGrants = await Db.ScalarAsync(
            licensingConnection,
            ActiveGrantCountSql,
            cancellationToken,
            tenantId.ToString("D"),
            checkout.OrderId,
            checkout.SubscriptionId).ConfigureAwait(true);
        activeGrants.ShouldBe(1);
    }

    private static async Task AssertNoRepublishAsync(
        CommerceStack stack,
        CommerceMessageCapture capture,
        IReadOnlyCollection<Guid> envelopeIds,
        CancellationToken cancellationToken)
    {
        var desired = await capture.DrainBrokerAsync(capture.DesiredQueue, CommerceMessaging.LicenseDesired, cancellationToken).ConfigureAwait(true);
        var state = await capture.DrainBrokerAsync(capture.StateQueue, CommerceMessaging.LicenseState, cancellationToken).ConfigureAwait(true);
        desired.Concat(state).Where(message => envelopeIds.Contains(message.EnvelopeId)).ShouldBeEmpty(
            "The consumer must not publish a second copy of an already consumed baseline envelope.");
        var ids = envelopeIds.ToArray();
        (await Db.ScalarAsync(
            stack.Postgres.Orders.ConnectionString,
            OrdersOutboxByIdSql,
            cancellationToken,
            ids).ConfigureAwait(true)).ShouldBe(0);
        (await Db.ScalarAsync(
            stack.Postgres.Licensing.ConnectionString,
            LicensingOutboxByIdSql,
            cancellationToken,
            ids).ConfigureAwait(true)).ShouldBe(0);
    }

    private static async Task AssertUnconsumedAsync(
        CommerceStack stack,
        string schema,
        Guid envelopeId,
        CancellationToken cancellationToken)
    {
        var count = await InboxCountAsync(stack, schema, envelopeId, cancellationToken).ConfigureAwait(false);
        count.ShouldBe(0, $"The original envelope {envelopeId} was already consumed before the candidate restarted.");
    }

    private static Task WaitInboxHandledAsync(
        CommerceStack stack,
        string schema,
        Guid envelopeId,
        CancellationToken cancellationToken) =>
        BoundedWait.UntilAsync(
            async probe => await InboxHandledCountAsync(stack, schema, envelopeId, probe).ConfigureAwait(false) == 1,
            TimeSpan.FromSeconds(60),
            $"The candidate did not record terminal Handled status for the original envelope {envelopeId}.",
            cancellationToken);

    private static Task<long> InboxHandledCountAsync(
        CommerceStack stack,
        string schema,
        Guid envelopeId,
        CancellationToken cancellationToken) =>
        Db.ScalarAsync(
            string.Equals(schema, OrdersMessagingSchema, StringComparison.Ordinal) ? stack.Postgres.Orders.ConnectionString : stack.Postgres.Licensing.ConnectionString,
            $"SELECT count(*) FROM {schema}.wolverine_incoming_envelopes WHERE id = $1 AND status = 'Handled'",
            cancellationToken,
            envelopeId);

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

    private static Guid PayloadGuid(JsonObject payload, string name) =>
        Guid.Parse(payload[name]?.GetValue<string>() ?? throw new InvalidOperationException($"The event payload has no {name}."));

    private static uint PayloadUInt(JsonObject payload, string name) =>
        payload[name]?.GetValue<uint>() ?? throw new InvalidOperationException($"The event payload has no {name}.");

    private sealed record OriginalRun(
        Checkout Checkout,
        Guid TenantId,
        uint DesiredRevision,
        Guid DesiredMessageId,
        ObservedEvent Desired,
        ObservedEvent State,
        HttpBearer CustomerDelegated,
        HttpBearer StaffDelegated);

    private sealed record ObservedEvent(CapturedBrokerMessage Broker, PersistedOutboxEnvelope Outbox);
}
