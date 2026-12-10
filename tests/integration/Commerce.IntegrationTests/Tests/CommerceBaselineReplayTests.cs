#pragma warning disable MA0051, RCS1140, SA1204, SA1600, SA1611, SA1615, SA1642, VSTHRD202
using Commerce.IntegrationTests.Infrastructure;
using SharedKernel.Core.MultiTenancy;
using Shouldly;
using Teck.Cloud.Commerce.Contracts;
using Wolverine.Util;
using Xunit;

namespace Commerce.IntegrationTests.Tests;

/// <summary>Replays actual approved-legacy-producer broker and persisted-outbox envelopes.</summary>
/// <param name="keycloak">The shared disposable identity provider.</param>
[Collection(CommerceIntegrationSuite.Name)]
public sealed class CommerceBaselineReplayTests(CommerceKeycloakFixture keycloak)
{
    private const string LicensingSchema = "licensing_messages";

    /// <summary>
    /// Replays the exact desired broker bytes and stages the exact persisted state outbox body captured from
    /// producer a17e774 as an unchanged pending row. Restarting the candidate producer must recover that row
    /// with its original identity and bytes and commit one durable order effect.
    /// </summary>
    /// <returns>The baseline recovery assertion task.</returns>
    [Fact]
    public async Task LegacyDesiredBrokerAndPersistedStateOutboxRecoverAcrossRestartConsumeOnce()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var baseline = LegacyV1Baseline.Load();
        var directory = new FixtureAndCapturedTenantDirectory(baseline.TenantId, keycloak.TenantOneId);
        await using var stack = await CommerceStack.StartAsync(
            keycloak,
            cancellationToken,
            dataAccessWitness: null,
            tenantDirectoryOverride: directory).ConfigureAwait(true);
        var customerToken = (await keycloak.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true)).AccessToken;
        var staffToken = await keycloak.StaffTokenAsync(keycloak.StaffFull, cancellationToken).ConfigureAwait(true);
        using var customer = new CommerceHttp(stack.CustomerGatewayAddress);
        using var admin = new CommerceHttp(stack.AdminGatewayAddress);
        var live = await CommerceFlow.ActivateAsync(
            stack,
            customer,
            admin,
            keycloak.CustomerA,
            customerToken,
            staffToken,
            "shared",
            [],
            cancellationToken).ConfigureAwait(true);
        await RenameOrderAsync(stack, live, baseline, cancellationToken).ConfigureAwait(true);

        var capture = await CommerceMessageCapture.StartAsync(stack, cancellationToken).ConfigureAwait(true);
        try
        {
            await stack.StopOrdersAsync(cancellationToken).ConfigureAwait(true);
            await capture.ReplayBrokerAsync(baseline.DesiredBroker.ToCaptured(), cancellationToken).ConfigureAwait(true);
            await WaitInboxAsync(
                stack.Postgres.Licensing.ConnectionString,
                LicensingSchema,
                baseline.DesiredBroker.EnvelopeId,
                cancellationToken).ConfigureAwait(true);
            var grantCount = await Db.ScalarAsync(
                stack.Postgres.Licensing.ConnectionString,
                "SELECT count(*) FROM licensing.license_grants WHERE tenant_id = $1 AND order_id = $2 AND subscription_id = $3 AND desired_revision = $4 AND state = 'active' AND is_deleted = false",
                cancellationToken,
                baseline.TenantId.ToString("D"),
                baseline.OrderId,
                baseline.SubscriptionId,
                (long)baseline.DesiredRevision).ConfigureAwait(true);
            grantCount.ShouldBe(1);
            var source = await Db.TextAsync(
                stack.Postgres.Licensing.ConnectionString,
                "SELECT source_message_id::text FROM licensing.license_grants WHERE tenant_id = $1 AND order_id = $2 AND subscription_id = $3 AND desired_revision = $4 AND state = 'active' AND is_deleted = false",
                cancellationToken,
                baseline.TenantId.ToString("D"),
                baseline.OrderId,
                baseline.SubscriptionId,
                (long)baseline.DesiredRevision).ConfigureAwait(true);
            source.ShouldBe(baseline.DesiredMessageId.ToString("D"));

            var outboxEnvelope = baseline.StateOutbox;
            outboxEnvelope.MessageType.ShouldBe(typeof(LicenseStateEvent).ToMessageTypeName());
            outboxEnvelope.ContentType.ShouldBe("application/json");
            outboxEnvelope.TenantId.ShouldBe(baseline.TenantId.ToString("D"));
            var destination = outboxEnvelope.Destination
                ?? throw new InvalidOperationException("The persisted state outbox envelope has no destination.");
            destination.ShouldBe(new Uri("rabbitmq://exchange/" + baseline.StateBroker.Exchange));

            await stack.StartOrdersAsync(cancellationToken).ConfigureAwait(true);
            await BoundedWait.UntilAsync(
                async probe => await Db.ScalarAsync(
                    stack.Postgres.Orders.ConnectionString,
                    "SELECT \"AppliedDesiredRevision\" FROM orders.\"Orders\" WHERE \"Id\" = $1",
                    probe,
                    baseline.OrderId).ConfigureAwait(true) == baseline.DesiredRevision,
                TimeSpan.FromSeconds(60),
                "The candidate state did not settle before the captured state recovery.",
                cancellationToken).ConfigureAwait(true);
            var licenseRevisionBeforeRecovery = await Db.ScalarAsync(
                stack.Postgres.Orders.ConnectionString,
                "SELECT \"LicenseRevision\" FROM orders.\"Orders\" WHERE \"Id\" = $1",
                cancellationToken,
                baseline.OrderId).ConfigureAwait(true);
            licenseRevisionBeforeRecovery.ShouldBe(
                1,
                "The candidate state must land at license revision 1 so recovering the captured revision 2 is a distinct durable effect.");
            var revisionBeforeRecovery = await Db.ScalarAsync(
                stack.Postgres.Orders.ConnectionString,
                "SELECT \"Revision\" FROM orders.\"Orders\" WHERE \"Id\" = $1",
                cancellationToken,
                baseline.OrderId).ConfigureAwait(true);

            await BoundedWait.UntilAsync(
                async probe => await Db.ScalarAsync(
                    stack.Postgres.Licensing.ConnectionString,
                    "SELECT count(*) FROM licensing_messages.wolverine_outgoing_envelopes",
                    probe).ConfigureAwait(true) == 0,
                TimeSpan.FromSeconds(30),
                "The candidate state row was not fully sent before staging the captured row.",
                cancellationToken).ConfigureAwait(true);

            await stack.Licensing.StopAsync(cancellationToken).ConfigureAwait(true);
            await capture.StageOutboxAsync(orders: false, outboxEnvelope, baseline.StateOutboxBody, cancellationToken).ConfigureAwait(true);
            var pendingRow = await Db.ScalarAsync(
                stack.Postgres.Licensing.ConnectionString,
                "SELECT count(*) FROM licensing_messages.wolverine_outgoing_envelopes WHERE id = $1 AND owner_id = 0 AND message_type = $2 AND destination = $3 AND attempts = $4 AND deliver_by IS NULL AND body = $5",
                cancellationToken,
                baseline.StateBroker.EnvelopeId,
                baseline.StateBroker.MessageType,
                destination.ToString(),
                outboxEnvelope.Attempts,
                baseline.StateOutboxBody).ConfigureAwait(true);
            pendingRow.ShouldBe(1, "The unchanged captured state row must be pending in the real outbox before restart.");
            var (retainedBeforeId, retainedBeforeType, retainedBeforeBody) =
                await capture.ReadCapturedOutboxAsync(orders: false, baseline.StateBroker.EnvelopeId, cancellationToken).ConfigureAwait(true)
                ?? throw new InvalidOperationException("The capture mirror did not retain the staged state outbox row.");
            retainedBeforeId.ShouldBe(baseline.StateBroker.EnvelopeId);
            retainedBeforeType.ShouldBe(baseline.StateBroker.MessageType);
            retainedBeforeBody.AsSpan().SequenceEqual(baseline.StateOutboxBody).ShouldBeTrue(
                "The capture mirror must retain the exact persisted state outbox bytes before recovery.");

            await stack.Licensing.StartAsync(cancellationToken).ConfigureAwait(true);
            await BoundedWait.UntilAsync(
                async probe => await Db.ScalarAsync(
                    stack.Postgres.Licensing.ConnectionString,
                    "SELECT count(*) FROM licensing_messages.wolverine_outgoing_envelopes WHERE id = $1",
                    probe,
                    baseline.StateBroker.EnvelopeId).ConfigureAwait(true) == 0
                    && await Db.ScalarAsync(
                        stack.Postgres.Orders.ConnectionString,
                        "SELECT count(*) FROM orders_messaging.wolverine_incoming_envelopes WHERE id = $1 AND status = 'Handled'",
                        probe,
                        baseline.StateBroker.EnvelopeId).ConfigureAwait(true) == 1
                    && await Db.ScalarAsync(
                        stack.Postgres.Orders.ConnectionString,
                        "SELECT \"LicenseRevision\" FROM orders.\"Orders\" WHERE \"Id\" = $1",
                        probe,
                        baseline.OrderId).ConfigureAwait(true) == 2,
                TimeSpan.FromSeconds(90),
                "The restarted candidate did not recover the pending state outbox row into one durable order effect.",
                cancellationToken).ConfigureAwait(true);
            var (retainedAfterId, retainedAfterType, retainedAfterBody) =
                await capture.ReadCapturedOutboxAsync(orders: false, baseline.StateBroker.EnvelopeId, cancellationToken).ConfigureAwait(true)
                ?? throw new InvalidOperationException("The capture mirror lost the recovered state outbox row.");
            retainedAfterId.ShouldBe(baseline.StateBroker.EnvelopeId);
            retainedAfterType.ShouldBe(baseline.StateBroker.MessageType);
            retainedAfterBody.AsSpan().SequenceEqual(baseline.StateOutboxBody).ShouldBeTrue(
                "Recovery must not rewrite the captured outbox identity or bytes.");
            var recoveredBroker = await WaitForCapturedBrokerAsync(
                capture,
                capture.StateQueue,
                CommerceMessaging.LicenseState,
                baseline.StateBroker.EnvelopeId,
                cancellationToken).ConfigureAwait(true);
            recoveredBroker.MessageType.ShouldBe(baseline.StateBroker.MessageType);
            recoveredBroker.ContentType.ShouldBe(baseline.StateBroker.ContentType);
            recoveredBroker.TenantId.ShouldBe(baseline.StateBroker.TenantId);
            recoveredBroker.Body.AsSpan().SequenceEqual(baseline.StateBroker.Body).ShouldBeTrue(
                "The recovered broker delivery must retain the captured state envelope bytes exactly.");
            var revisionAfterRecovery = await Db.ScalarAsync(
                stack.Postgres.Orders.ConnectionString,
                "SELECT \"Revision\" FROM orders.\"Orders\" WHERE \"Id\" = $1",
                cancellationToken,
                baseline.OrderId).ConfigureAwait(true);
            revisionAfterRecovery.ShouldBe(
                revisionBeforeRecovery + 1,
                "The recovered state row must produce exactly one new order revision.");

            var state = await Db.TextAsync(
                stack.Postgres.Orders.ConnectionString,
                "SELECT concat_ws('|', \"LicenseState\"::text, \"LicenseRevision\"::text, \"LicenseKeyId\", \"LicenseExpiresAt\"::text) FROM orders.\"Orders\" WHERE \"Id\" = $1",
                cancellationToken,
                baseline.OrderId).ConfigureAwait(true);
            state.ShouldBe("2|2|K1|2036-12-31 00:00:00+00");
            var snapshotBeforeDuplicate = await Db.TextAsync(
                stack.Postgres.Orders.ConnectionString,
                "SELECT concat_ws('|', \"Revision\"::text, \"AppliedDesiredRevision\"::text, \"LicenseState\"::text, \"LicenseRevision\"::text, \"LicenseKeyId\", \"LicenseExpiresAt\"::text) FROM orders.\"Orders\" WHERE \"Id\" = $1",
                cancellationToken,
                baseline.OrderId).ConfigureAwait(true);
            snapshotBeforeDuplicate.ShouldNotBeNullOrWhiteSpace();

            var duplicates = DuplicateCount(stack.OrdersLogs.AllMessages(), baseline.StateBroker.EnvelopeId);
            await capture.ReplayBrokerAsync(baseline.StateBroker.ToCaptured(), cancellationToken).ConfigureAwait(true);
            await WaitForDuplicateAsync(stack.OrdersLogs, baseline.StateBroker.EnvelopeId, duplicates + 1, cancellationToken).ConfigureAwait(true);
            var snapshotAfterDuplicate = await Db.TextAsync(
                stack.Postgres.Orders.ConnectionString,
                "SELECT concat_ws('|', \"Revision\"::text, \"AppliedDesiredRevision\"::text, \"LicenseState\"::text, \"LicenseRevision\"::text, \"LicenseKeyId\", \"LicenseExpiresAt\"::text) FROM orders.\"Orders\" WHERE \"Id\" = $1",
                cancellationToken,
                baseline.OrderId).ConfigureAwait(true);
            snapshotAfterDuplicate.ShouldBe(snapshotBeforeDuplicate);
            (await Db.ScalarAsync(
                stack.Postgres.Orders.ConnectionString,
                "SELECT count(*) FROM orders_messaging.wolverine_incoming_envelopes WHERE id = $1 AND status = 'Handled'",
                cancellationToken,
                baseline.StateBroker.EnvelopeId).ConfigureAwait(true)).ShouldBe(1);
            (await Db.ScalarAsync(
                stack.Postgres.Licensing.ConnectionString,
                "SELECT count(*) FROM licensing_messages.wolverine_outgoing_envelopes WHERE id = $1",
                cancellationToken,
                baseline.StateBroker.EnvelopeId).ConfigureAwait(true)).ShouldBe(0);
            (await Db.ScalarAsync(
                stack.Postgres.Licensing.ConnectionString,
                "SELECT count(*) FROM licensing.license_grants WHERE tenant_id = $1 AND order_id = $2 AND subscription_id = $3 AND desired_revision = $4 AND is_deleted = false",
                cancellationToken,
                baseline.TenantId.ToString("D"),
                baseline.OrderId,
                baseline.SubscriptionId,
                (long)baseline.DesiredRevision).ConfigureAwait(true)).ShouldBe(1);
        }
        finally
        {
            if (!stack.Orders.IsRunning)
            {
                await stack.Orders.StartAsync(CancellationToken.None).ConfigureAwait(true);
            }

            if (!stack.Licensing.IsRunning)
            {
                await stack.Licensing.StartAsync(CancellationToken.None).ConfigureAwait(true);
            }

            await capture.DisposeAsync().ConfigureAwait(true);
        }
    }

    private static async Task RenameOrderAsync(
        CommerceStack stack,
        Checkout live,
        LegacyV1Baseline baseline,
        CancellationToken cancellationToken)
    {
        var orders = stack.Postgres.Orders.ConnectionString;
        _ = await Db.ExecuteAsync(
            orders,
            "DELETE FROM orders.\"OrderAudit\" WHERE \"OrderId\" = $1",
            cancellationToken,
            live.OrderId).ConfigureAwait(true);
        _ = await Db.ExecuteAsync(
            orders,
            "UPDATE orders.\"Orders\" SET \"Id\" = $2, \"SubscriptionId\" = $3, \"TenantId\" = $4, \"DesiredRevision\" = $5, \"DesiredEnabled\" = TRUE, \"DesiredNotAfter\" = $6, \"DesiredUpdatedAt\" = NOW(), \"AppliedDesiredRevision\" = 0, \"LicenseState\" = 0, \"LicenseRevision\" = NULL, \"LicenseKeyId\" = NULL, \"LicenseExpiresAt\" = NULL WHERE \"Id\" = $1",
            cancellationToken,
            live.OrderId,
            baseline.OrderId,
            baseline.SubscriptionId,
            baseline.TenantId.ToString("D"),
            (long)baseline.DesiredRevision,
            baseline.DesiredNotAfter).ConfigureAwait(true);
    }

    private static async Task<CapturedBrokerMessage> WaitForCapturedBrokerAsync(
        CommerceMessageCapture capture,
        string queue,
        string exchange,
        Guid envelopeId,
        CancellationToken cancellationToken)
    {
        var drained = new List<CapturedBrokerMessage>();
        CapturedBrokerMessage? observed = null;
        await BoundedWait.UntilAsync(
            async probe =>
            {
                drained.AddRange(await capture.DrainBrokerAsync(queue, exchange, probe).ConfigureAwait(false));
                observed = drained.FirstOrDefault(message => message.EnvelopeId == envelopeId);
                return observed is not null;
            },
            TimeSpan.FromSeconds(30),
            $"The candidate did not publish the recovered envelope {envelopeId}.",
            cancellationToken).ConfigureAwait(true);
        return observed ?? throw new InvalidOperationException($"The recovered envelope {envelopeId} was not captured.");
    }

    private static Task WaitInboxAsync(
        string connectionString,
        string schema,
        Guid envelopeId,
        CancellationToken cancellationToken) =>
        BoundedWait.UntilAsync(
            async probe => await Db.ScalarAsync(
                connectionString,
                $"SELECT count(*) FROM {schema}.wolverine_incoming_envelopes WHERE id = $1 AND status = 'Handled'",
                probe,
                envelopeId).ConfigureAwait(true) == 1,
            TimeSpan.FromSeconds(60),
            "The captured envelope was not consumed by the candidate.",
            cancellationToken);

    private static Task WaitForDuplicateAsync(
        HostLogCapture logs,
        Guid envelopeId,
        int expected,
        CancellationToken cancellationToken) =>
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

    private sealed class FixtureAndCapturedTenantDirectory(Guid capturedTenant, Guid fixtureTenant) : ITenantDirectory
    {
        public Task<bool> IsActiveAsync(string tenantId, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(Guid.TryParseExact(tenantId, "D", out var candidate)
                && (candidate == capturedTenant || candidate == fixtureTenant));
        }
    }
}
