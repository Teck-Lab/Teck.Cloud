using RabbitMQ.Client;

namespace SharedKernel.Infrastructure.IntegrationTests;

/// <summary>Reads committed durable broker envelopes without consuming a production listener queue.</summary>
internal static class BrokerQueueProbe
{
    /// <summary>Drains every currently available envelope from one durable queue.</summary>
    /// <param name="broker">The real RabbitMQ endpoint.</param>
    /// <param name="queue">The durable queue to read.</param>
    /// <param name="cancellationToken">Operation cancellation.</param>
    /// <returns>The observed physical envelopes.</returns>
    public static async Task<IReadOnlyList<Envelope>> DrainAsync(string broker, string queue, CancellationToken cancellationToken)
    {
        var connection = await new ConnectionFactory { Uri = new Uri(broker) }.CreateConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var disposeConnection = connection.ConfigureAwait(false);
        var channel = await connection.CreateChannelAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        await using var disposeChannel = channel.ConfigureAwait(false);
        var envelopes = new List<Envelope>();
        while (await channel.BasicGetAsync(queue, autoAck: true, cancellationToken).ConfigureAwait(false) is { } delivery)
        {
            envelopes.Add(new Envelope(
                queue,
                Guid.TryParse(delivery.BasicProperties.MessageId, out var id) ? id : Guid.Empty,
                delivery.BasicProperties.Type,
                delivery.BasicProperties.ContentType,
                delivery.Body.ToArray()));
        }

        return envelopes;
    }

    /// <summary>One physical AMQP envelope read from a durable capture queue.</summary>
    /// <param name="Queue">The source queue.</param>
    /// <param name="MessageId">The Wolverine envelope identity.</param>
    /// <param name="MessageType">The wire message type alias.</param>
    /// <param name="ContentType">The wire content type.</param>
    /// <param name="Body">The wire payload bytes.</param>
    internal sealed record Envelope(string Queue, Guid MessageId, string? MessageType, string? ContentType, byte[] Body);
}
