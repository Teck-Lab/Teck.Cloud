using System.Text.Json;
using RabbitMQ.Client;
using Shouldly;
using Teck.Cloud.Commerce.Contracts;
using Wolverine.Util;

namespace Orders.IntegrationTests;

/// <summary>Answers real committed Orders messages at the RabbitMQ boundary without a Licensing host.</summary>
internal static class OrdersLicenseDelivery
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    internal static async Task BindAsync(OrdersHarness harness, CancellationToken cancellationToken)
    {
        var connection = await ConnectAsync(harness, cancellationToken).ConfigureAwait(false);
        await using var connectionLifetime = connection.ConfigureAwait(false);
        var channel = await connection.CreateChannelAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        await using var channelLifetime = channel.ConfigureAwait(false);
        _ = await channel.QueueDeclareAsync(harness.DesiredQueue, durable: true, exclusive: false, autoDelete: false, cancellationToken: cancellationToken).ConfigureAwait(false);
        await channel.QueueBindAsync(harness.DesiredQueue, CommerceMessaging.LicenseDesired, CommerceMessaging.LicenseDesired, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<LicenseDesiredEvent> ReadDesiredAsync(
        OrdersHarness harness,
        Checkout order,
        Guid tenant,
        uint afterGeneration,
        CancellationToken cancellationToken)
    {
        var connection = await ConnectAsync(harness, cancellationToken).ConfigureAwait(false);
        await using var connectionLifetime = connection.ConfigureAwait(false);
        var channel = await connection.CreateChannelAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        await using var channelLifetime = channel.ConfigureAwait(false);
        LicenseDesiredEvent? current = null;
        await BoundedWait.UntilAsync(
        async ct =>
        {
            var message = await channel.BasicGetAsync(harness.DesiredQueue, autoAck: true, ct).ConfigureAwait(false);
            if (message is null)
            {
                return false;
            }

            var desired = JsonSerializer.Deserialize<LicenseDesiredEvent>(message.Body.Span, JsonOptions).ShouldNotBeNull();
            if (desired.OrderId != order.OrderId || desired.Revision <= afterGeneration || !desired.Enabled)
            {
                return false;
            }

            desired.TenantId.ShouldBe(tenant);
            desired.SubscriptionId.ShouldBe(order.SubscriptionId);
            message.BasicProperties.Type.ShouldBe(typeof(LicenseDesiredEvent).ToMessageTypeName());
            message.BasicProperties.ContentType.ShouldBe("application/json");
            current = desired;
            return true;
        },
        TimeSpan.FromSeconds(90),
        "Orders did not deliver the committed entitlement generation to RabbitMQ.",
        cancellationToken).ConfigureAwait(false);
        return current.ShouldNotBeNull();
    }

    internal static async Task PublishAsync(OrdersHarness harness, LicenseStateEvent outcome, CancellationToken cancellationToken)
    {
        var connection = await ConnectAsync(harness, cancellationToken).ConfigureAwait(false);
        await using var connectionLifetime = connection.ConfigureAwait(false);
        var channel = await connection.CreateChannelAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        await using var channelLifetime = channel.ConfigureAwait(false);
        var properties = new BasicProperties
        {
            MessageId = outcome.MessageId.ToString("D"),
            ContentType = "application/json",
            Type = typeof(LicenseStateEvent).ToMessageTypeName(),
            Headers = new Dictionary<string, object?>(StringComparer.Ordinal) { ["tenant-id"] = outcome.TenantId.ToString("D") },
            Persistent = true,
        };
        await channel.BasicPublishAsync(
            string.Empty,
            CommerceMessaging.LicenseState,
            mandatory: true,
            properties,
            JsonSerializer.SerializeToUtf8Bytes(outcome, JsonOptions),
            cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<LicenseStateEvent> ActivateAsync(
        OrdersHarness harness,
        Checkout order,
        Guid tenant,
        uint afterGeneration,
        CancellationToken cancellationToken)
    {
        var desired = await ReadDesiredAsync(harness, order, tenant, afterGeneration, cancellationToken).ConfigureAwait(false);
        desired.Enabled.ShouldBeTrue();
        var signedRevision = checked(desired.Revision + 100u);
        var envelope = OrdersLicenseScript.Envelope(signedRevision).License;
        var outcome = new LicenseStateEvent(
            Guid.NewGuid(),
            DateTimeOffset.UtcNow,
            tenant,
            order.OrderId,
            order.SubscriptionId,
            desired.Revision,
            desired.Revision,
            CommerceMessaging.ActiveState,
            signedRevision,
            envelope.KeyId,
            envelope.ExpiresAt.ToDateTimeOffset());
        harness.Licenses.Provide(order.OrderId, signedRevision);
        await PublishAsync(harness, outcome, cancellationToken).ConfigureAwait(false);
        await BoundedWait.UntilAsync(
            async ct => (await Db.ScalarAsync(
                harness.Postgres.Orders.ConnectionString,
                """SELECT "AppliedDesiredRevision" FROM orders."Orders" WHERE "Id" = $1""",
                ct,
                order.OrderId).ConfigureAwait(false)) == desired.Revision,
            TimeSpan.FromSeconds(45),
            "Orders did not commit the RabbitMQ license outcome.",
            cancellationToken).ConfigureAwait(false);
        return outcome;
    }

    private static Task<IConnection> ConnectAsync(OrdersHarness harness, CancellationToken cancellationToken) =>
        new ConnectionFactory { Uri = harness.Rabbit.Uri }.CreateConnectionAsync(cancellationToken);
}
