#pragma warning disable MA0051, RCS1140, SA1204, SA1600, SA1611, SA1615, SA1642, VSTHRD202
using Commerce.IntegrationTests.Infrastructure;
using SharedKernel.Core.MultiTenancy;
using Shouldly;
using Teck.Cloud.Commerce.Contracts;
using Wolverine.Runtime.Serialization;
using Wolverine.Util;
using Xunit;

namespace Commerce.IntegrationTests.Tests;

/// <summary>Replays actual approved-legacy-producer broker and persisted-outbox envelopes.</summary>
/// <param name="keycloak">The shared disposable identity provider.</param>
[Collection(CommerceIntegrationSuite.Name)]
public sealed class CommerceBaselineReplayTests(CommerceKeycloakFixture keycloak)
{
    private const string OrdersSchema = "orders_messaging";
    private const string LicensingSchema = "licensing_messages";

    /// <summary>
    /// Replays the exact desired broker bytes and the exact persisted state outbox body captured from
    /// producer a17e774. Unchanged IDs and bytes must produce one durable order/license effect.
    /// </summary>
    /// <returns>The baseline replay assertion task.</returns>
    [Fact]
    public async Task LegacyDesiredBrokerAndPersistedStateOutboxReplayConsumeOnce()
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

            var outboxEnvelope = EnvelopeSerializer.Deserialize(baseline.StateOutboxBody);
            outboxEnvelope.Id.ShouldBe(baseline.StateBroker.EnvelopeId);
            outboxEnvelope.MessageType.ShouldBe(typeof(LicenseStateEvent).ToMessageTypeName());
            outboxEnvelope.ContentType.ShouldBe("application/json");
            outboxEnvelope.Data.ShouldNotBeNull().AsSpan().SequenceEqual(baseline.StateBroker.Body).ShouldBeTrue(
                "The persisted outbox payload must be the captured state payload byte-for-byte.");

            await stack.StartOrdersAsync(cancellationToken).ConfigureAwait(true);
            await BoundedWait.UntilAsync(
                async probe => await Db.ScalarAsync(
                    stack.Postgres.Orders.ConnectionString,
                    "SELECT \"AppliedDesiredRevision\" FROM orders.\"Orders\" WHERE \"Id\" = $1",
                    probe,
                    baseline.OrderId).ConfigureAwait(true) == baseline.DesiredRevision,
                TimeSpan.FromSeconds(60),
                "The candidate state did not settle before the captured state replay.",
                cancellationToken).ConfigureAwait(true);
            await capture.ReplayOutboxAsync(
                new PersistedOutboxEnvelope(outboxEnvelope.Id, outboxEnvelope.MessageType ?? throw new InvalidOperationException("No state message type."), outboxEnvelope),
                baseline.TenantId,
                baseline.StateBroker.Exchange,
                cancellationToken).ConfigureAwait(true);
            await WaitInboxAsync(
                stack.Postgres.Orders.ConnectionString,
                OrdersSchema,
                baseline.StateBroker.EnvelopeId,
                cancellationToken).ConfigureAwait(true);
            await BoundedWait.UntilAsync(
                async probe => await Db.ScalarAsync(
                    stack.Postgres.Orders.ConnectionString,
                    "SELECT \"AppliedDesiredRevision\" FROM orders.\"Orders\" WHERE \"Id\" = $1",
                    probe,
                    baseline.OrderId).ConfigureAwait(true) == baseline.DesiredRevision
                    && await Db.ScalarAsync(
                        stack.Postgres.Orders.ConnectionString,
                        "SELECT \"LicenseRevision\" FROM orders.\"Orders\" WHERE \"Id\" = $1",
                        probe,
                        baseline.OrderId).ConfigureAwait(true) == 2,
                TimeSpan.FromSeconds(60),
                "The captured state outbox body did not apply its desired generation.",
                cancellationToken).ConfigureAwait(true);

            var state = await Db.TextAsync(
                stack.Postgres.Orders.ConnectionString,
                "SELECT concat_ws('|', \"LicenseState\"::text, \"LicenseRevision\"::text, \"LicenseKeyId\", \"LicenseExpiresAt\"::text) FROM orders.\"Orders\" WHERE \"Id\" = $1",
                cancellationToken,
                baseline.OrderId).ConfigureAwait(true);
            state.ShouldBe("2|2|K1|2036-12-31 00:00:00+00");
            var revisionAfterFirst = await Db.ScalarAsync(
                stack.Postgres.Orders.ConnectionString,
                "SELECT \"Revision\" FROM orders.\"Orders\" WHERE \"Id\" = $1",
                cancellationToken,
                baseline.OrderId).ConfigureAwait(true);

            await capture.ReplayOutboxAsync(
                new PersistedOutboxEnvelope(outboxEnvelope.Id, outboxEnvelope.MessageType ?? throw new InvalidOperationException("No state message type."), outboxEnvelope),
                baseline.TenantId,
                baseline.StateBroker.Exchange,
                cancellationToken).ConfigureAwait(true);
            await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken).ConfigureAwait(true);
            var revisionAfterDuplicate = await Db.ScalarAsync(
                stack.Postgres.Orders.ConnectionString,
                "SELECT \"Revision\" FROM orders.\"Orders\" WHERE \"Id\" = $1",
                cancellationToken,
                baseline.OrderId).ConfigureAwait(true);
            revisionAfterDuplicate.ShouldBe(revisionAfterFirst);
            (await Db.ScalarAsync(
                stack.Postgres.Orders.ConnectionString,
                "SELECT count(*) FROM orders_messaging.wolverine_incoming_envelopes WHERE id = $1",
                cancellationToken,
                baseline.StateBroker.EnvelopeId).ConfigureAwait(true)).ShouldBe(1);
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

    private static Task WaitInboxAsync(
        string connectionString,
        string schema,
        Guid envelopeId,
        CancellationToken cancellationToken) =>
        BoundedWait.UntilAsync(
            async probe => await Db.ScalarAsync(
                connectionString,
                $"SELECT count(*) FROM {schema}.wolverine_incoming_envelopes WHERE id = $1",
                probe,
                envelopeId).ConfigureAwait(true) == 1,
            TimeSpan.FromSeconds(60),
            "The captured envelope was not consumed by the candidate.",
            cancellationToken);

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
