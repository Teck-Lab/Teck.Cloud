using MemoryPack;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using RabbitMQ.Client;
using SharedKernel.Core.MultiTenancy;
using Shouldly;
using Wolverine.Util;

namespace SharedKernel.Infrastructure.IntegrationTests;

/// <summary>Replays the same physical RabbitMQ binary envelope against Wolverine's durable inbox.</summary>
internal static class BinaryInboxProbe
{
    public static async Task VerifyAsync(IHost host, string broker, string database, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        var connection = await new ConnectionFactory { Uri = new Uri(broker) }.CreateConnectionAsync(deadline.Token).ConfigureAwait(false);
        await using var disposeConnection = connection.ConfigureAwait(false);
        var channel = await connection.CreateChannelAsync(
            new CreateChannelOptions(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true),
            deadline.Token).ConfigureAwait(false);
        await using var disposeChannel = channel.ConfigureAwait(false);

        var message = new PublishedExternally { RecordId = Guid.NewGuid() };
        var envelopeId = Guid.NewGuid();
        var payload = MemoryPackSerializer.Serialize(message);
        await PublishAsync(channel, envelopeId, payload, deadline.Token).ConfigureAwait(false);
        await WaitHandledAsync(database, envelopeId, deadline.Token).ConfigureAwait(false);
        host.Services.GetRequiredService<DeliveryAttempts>().Count(message.RecordId).ShouldBe(2);
        await AssertSingleDeliveryAsync(host, message.RecordId, deadline.Token).ConfigureAwait(false);

        // Redeliver the exact same binary envelope after it was handled; the durable inbox must
        // suppress the handler and leave the single committed effect unchanged.
        await PublishAsync(channel, envelopeId, payload, deadline.Token).ConfigureAwait(false);
        var barrier = new PublishedExternally { RecordId = Guid.NewGuid() };
        var barrierId = Guid.NewGuid();
        await PublishAsync(channel, barrierId, MemoryPackSerializer.Serialize(barrier), deadline.Token).ConfigureAwait(false);
        await WaitHandledAsync(database, barrierId, deadline.Token).ConfigureAwait(false);
        host.Services.GetRequiredService<DeliveryAttempts>().Count(message.RecordId).ShouldBe(2);
        await AssertSingleDeliveryAsync(host, message.RecordId, deadline.Token).ConfigureAwait(false);
    }

    private static async Task AssertSingleDeliveryAsync(IHost host, Guid recordId, CancellationToken cancellationToken)
    {
        var scope = host.Services.CreateAsyncScope();
        await using var disposeScope = scope.ConfigureAwait(false);
        scope.ServiceProvider.GetRequiredService<OperationContext>().Initialize(DataScope.Global);
        var deliveries = await scope.ServiceProvider.GetRequiredService<MessageDbContext>()
            .Set<Delivery>()
            .CountAsync(row => row.Id == recordId, cancellationToken).ConfigureAwait(false);
        deliveries.ShouldBe(1);
    }

    private static ValueTask PublishAsync(
        IChannel channel,
        Guid envelopeId,
        byte[] payload,
        CancellationToken cancellationToken) =>
        channel.BasicPublishAsync(
            string.Empty,
            "test-deliveries",
            mandatory: true,
            new BasicProperties
            {
                MessageId = envelopeId.ToString(),
                Type = typeof(PublishedExternally).ToMessageTypeName(),
                ContentType = "binary/memorypack",
                Persistent = true,
            },
            payload,
            cancellationToken);

    private static async Task WaitHandledAsync(string database, Guid envelopeId, CancellationToken cancellationToken)
    {
        var connection = new NpgsqlConnection(database);
        await using var disposeConnection = connection.ConfigureAwait(false);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        var command = new NpgsqlCommand("SELECT count(*) FROM messages.wolverine_incoming_envelopes WHERE id = @id AND status = 'Handled'", connection);
        await using var disposeCommand = command.ConfigureAwait(false);
        _ = command.Parameters.AddWithValue("id", envelopeId);
        while ((long)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))! == 0)
        {
            await Task.Delay(50, cancellationToken).ConfigureAwait(false);
        }
    }
}
