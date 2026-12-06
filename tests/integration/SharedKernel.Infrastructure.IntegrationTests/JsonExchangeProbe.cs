using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using RabbitMQ.Client;
using Shouldly;
using Wolverine;
using Wolverine.Util;

namespace SharedKernel.Infrastructure.IntegrationTests;

/// <summary>Verifies two explicitly JSON-routed exchanges keep their v1 wire contract on RabbitMQ.</summary>
internal static class JsonExchangeProbe
{
    internal const string DesiredExchange = "test-v1-desired";
    internal const string StateExchange = "test-v1-state";

    public static async Task VerifyAsync(IHost host, string broker, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        var bus = host.Services.GetRequiredService<IMessageBus>();
        var desired = new JsonDesiredProbe { RecordId = Guid.NewGuid(), TenantId = Guid.NewGuid().ToString("D"), Revision = 7 };
        var state = new JsonStateProbe { RecordId = Guid.NewGuid(), State = "active", DesiredRevision = 7 };
        await bus.PublishAsync(desired).ConfigureAwait(false);
        await bus.PublishAsync(state).ConfigureAwait(false);

        var connection = await new ConnectionFactory { Uri = new Uri(broker) }.CreateConnectionAsync(deadline.Token).ConfigureAwait(false);
        await using var disposeConnection = connection.ConfigureAwait(false);
        var channel = await connection.CreateChannelAsync(cancellationToken: deadline.Token).ConfigureAwait(false);
        await using var disposeChannel = channel.ConfigureAwait(false);

        var desiredDelivery = await ReadAsync(channel, DesiredExchange + "-wire", deadline.Token).ConfigureAwait(false);
        AssertJsonMessage(desiredDelivery, typeof(JsonDesiredProbe), root =>
        {
            root["recordId"]!.GetValue<string>().ShouldBe(desired.RecordId.ToString("D"));
            root["tenantId"]!.GetValue<string>().ShouldBe(desired.TenantId);
            root["revision"]!.GetValue<uint>().ShouldBe(7u);
        });

        var stateDelivery = await ReadAsync(channel, StateExchange + "-wire", deadline.Token).ConfigureAwait(false);
        AssertJsonMessage(stateDelivery, typeof(JsonStateProbe), root =>
        {
            root["recordId"]!.GetValue<string>().ShouldBe(state.RecordId.ToString("D"));
            root["state"]!.GetValue<string>().ShouldBe("active");
            root["desiredRevision"]!.GetValue<uint>().ShouldBe(7u);
        });
    }

    private static async Task<BasicGetResult> ReadAsync(IChannel channel, string queue, CancellationToken cancellationToken)
    {
        while (true)
        {
            var delivery = await channel.BasicGetAsync(queue, autoAck: true, cancellationToken).ConfigureAwait(false);
            if (delivery is not null)
            {
                return delivery;
            }

            await Task.Delay(50, cancellationToken).ConfigureAwait(false);
        }
    }

    private static void AssertJsonMessage(BasicGetResult delivery, Type messageType, Action<JsonObject> assert)
    {
        delivery.BasicProperties.ContentType.ShouldBe("application/json");
        delivery.BasicProperties.Type.ShouldBe(messageType.ToMessageTypeName());
        var payload = JsonNode.Parse(delivery.Body.Span)!.AsObject();
        payload["id"]!.GetValue<string>().ShouldNotBeNullOrWhiteSpace();
        _ = payload["createdOn"].ShouldNotBeNull();
        _ = payload["metaData"].ShouldNotBeNull();
        assert(payload);
    }
}
