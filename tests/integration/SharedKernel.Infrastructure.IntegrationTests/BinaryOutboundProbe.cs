using MemoryPack;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using RabbitMQ.Client;
using Shouldly;
using Wolverine;
using Wolverine.Util;

namespace SharedKernel.Infrastructure.IntegrationTests;

/// <summary>Observes the default binary RabbitMQ envelope published through the durable outbox route.</summary>
internal static class BinaryOutboundProbe
{
    internal const string QueueName = "test-binary-wire";

    /// <summary>Publishes a real message and reads the broker envelope from a dedicated fan-out queue.</summary>
    /// <param name="host">The running foundation host.</param>
    /// <param name="broker">The real RabbitMQ endpoint.</param>
    /// <param name="cancellationToken">Operation cancellation.</param>
    /// <returns>The verification task.</returns>
    public static async Task VerifyAsync(IHost host, string broker, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        var message = new PublishedExternally { Id = Guid.NewGuid(), RecordId = Guid.NewGuid() };
        var bus = host.Services.GetRequiredService<IMessageBus>();
        await bus.PublishAsync(message).ConfigureAwait(false);

        var connection = await new ConnectionFactory { Uri = new Uri(broker) }.CreateConnectionAsync(deadline.Token).ConfigureAwait(false);
        await using var disposeConnection = connection.ConfigureAwait(false);
        var channel = await connection.CreateChannelAsync(cancellationToken: deadline.Token).ConfigureAwait(false);
        await using var disposeChannel = channel.ConfigureAwait(false);

        while (true)
        {
            var delivery = await channel.BasicGetAsync(QueueName, autoAck: true, deadline.Token).ConfigureAwait(false);
            if (delivery is null)
            {
                await Task.Delay(50, deadline.Token).ConfigureAwait(false);
                continue;
            }

            delivery.BasicProperties.ContentType.ShouldBe("binary/memorypack");
            delivery.BasicProperties.Type.ShouldBe(typeof(PublishedExternally).ToMessageTypeName());
            var decoded = MemoryPackSerializer.Deserialize<PublishedExternally>(delivery.Body.Span);
            if (decoded is null || decoded.RecordId != message.RecordId)
            {
                continue;
            }

            decoded.Id.ShouldBe(message.Id);
            Guid.TryParse(delivery.BasicProperties.MessageId, out var envelopeId).ShouldBeTrue(
                "The default binary broker envelope must carry a stable GUID message id.");
            envelopeId.ShouldNotBe(Guid.Empty);
            return;
        }
    }
}
