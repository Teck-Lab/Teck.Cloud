#pragma warning disable IDE0021, IDE0046, IDE0058, MA0048, SA1402, MA0051, SA1201, SA1202, SA1204, SA1600, SA1602, SA1611, SA1615, SA1642
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Shouldly;
using Wolverine;
using Wolverine.Runtime.Serialization;

namespace Commerce.IntegrationTests.Infrastructure;

/// <summary>Exact captured legacy-producer envelopes used by the baseline replay proof.</summary>
/// <param name="ProducerSha">The approved legacy producer commit.</param>
/// <param name="CapturedAtUtc">The capture instant.</param>
/// <param name="DesiredBroker">The real desired broker envelope.</param>
/// <param name="StateBroker">The real state broker envelope.</param>
/// <param name="StateOutboxBody">The exact persisted state outbox envelope body.</param>
/// <param name="StateOutbox">The decoded persisted state outbox envelope identity and payload.</param>
/// <param name="TenantId">The captured tenant binding.</param>
/// <param name="OrderId">The captured order binding.</param>
/// <param name="SubscriptionId">The captured subscription binding.</param>
/// <param name="DesiredMessageId">The desired event identity.</param>
/// <param name="DesiredRevision">The captured desired generation.</param>
/// <param name="DesiredNotAfter">The captured desired expiry.</param>
internal sealed record LegacyV1Baseline(
    string ProducerSha,
    DateTimeOffset CapturedAtUtc,
    LegacyBrokerEnvelope DesiredBroker,
    LegacyBrokerEnvelope StateBroker,
    byte[] StateOutboxBody,
    Envelope StateOutbox,
    Guid TenantId,
    Guid OrderId,
    Guid SubscriptionId,
    Guid DesiredMessageId,
    uint DesiredRevision,
    DateTimeOffset DesiredNotAfter)
{
    internal const string ExpectedProducerSha = "a17e774cdbbcf962a7391419a91dbbf53128e09c";

    /// <summary>Loads the committed capture.</summary>
    /// <returns>The captured envelopes and bindings.</returns>
    internal static LegacyV1Baseline Load()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Infrastructure", "Baselines", "legacy-v1-a17e774.json");
        using var document = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8));
        var root = document.RootElement;
        var desired = LegacyBrokerEnvelope.Parse(root.GetProperty("desiredBroker"));
        var state = LegacyBrokerEnvelope.Parse(root.GetProperty("stateBroker"));
        var desiredPayload = JsonNode.Parse(desired.Body)!.AsObject();
        var statePayload = JsonNode.Parse(state.Body)!.AsObject();
        var stateOutboxBody = Convert.FromBase64String(root.GetProperty("stateOutboxBodyBase64").GetString()!);
        var stateOutbox = EnvelopeSerializer.Deserialize(stateOutboxBody);
        stateOutbox.Id.ShouldBe(state.EnvelopeId);
        stateOutbox.MessageType.ShouldBe(state.MessageType);
        stateOutbox.ContentType.ShouldBe(state.ContentType);
        stateOutbox.Data.ShouldNotBeNull().AsSpan().SequenceEqual(state.Body).ShouldBeTrue(
            "The persisted state outbox payload must be the captured state payload byte-for-byte.");
        var capturedAt = DateTimeOffset.Parse(
            root.GetProperty("capturedAtUtc").GetString()!,
            System.Globalization.CultureInfo.InvariantCulture);
        var baseline = new LegacyV1Baseline(
            root.GetProperty("producerSha").GetString()!,
            capturedAt,
            desired,
            state,
            stateOutboxBody,
            stateOutbox,
            Guid.Parse(desiredPayload["tenantId"]!.GetValue<string>()),
            Guid.Parse(desiredPayload["orderId"]!.GetValue<string>()),
            Guid.Parse(desiredPayload["subscriptionId"]!.GetValue<string>()),
            Guid.Parse(desiredPayload["messageId"]!.GetValue<string>()),
            desiredPayload["revision"]!.GetValue<uint>(),
            DateTimeOffset.Parse(desiredPayload["notAfter"]!.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture));
        baseline.ProducerSha.ShouldBe(ExpectedProducerSha);
        statePayload["orderId"]!.GetValue<string>().ShouldBe(baseline.OrderId.ToString("D"));
        statePayload["subscriptionId"]!.GetValue<string>().ShouldBe(baseline.SubscriptionId.ToString("D"));
        return baseline;
    }
}

/// <summary>One exact broker envelope captured from the approved legacy producer.</summary>
/// <param name="Exchange">The source exchange.</param>
/// <param name="EnvelopeId">The Wolverine delivery identity.</param>
/// <param name="MessageType">The wire message type.</param>
/// <param name="ContentType">The wire content type.</param>
/// <param name="TenantId">The decoded tenant header.</param>
/// <param name="Body">The exact payload bytes.</param>
/// <param name="Headers">The exact AMQP headers.</param>
internal sealed record LegacyBrokerEnvelope(
    string Exchange,
    Guid EnvelopeId,
    string MessageType,
    string ContentType,
    string TenantId,
    byte[] Body,
    Dictionary<string, object?> Headers)
{
    internal static LegacyBrokerEnvelope Parse(JsonElement node) => new(
        node.GetProperty("exchange").GetString()!,
        Guid.Parse(node.GetProperty("envelopeId").GetString()!),
        node.GetProperty("messageType").GetString()!,
        node.GetProperty("contentType").GetString()!,
        node.GetProperty("tenantId").GetString()!,
        Convert.FromBase64String(node.GetProperty("bodyBase64").GetString()!),
        node.GetProperty("headers").EnumerateObject().ToDictionary(
            property => property.Name,
            property => DecodeHeader(property.Value.GetString()),
            StringComparer.Ordinal));

    internal CapturedBrokerMessage ToCaptured() =>
        new(Exchange, EnvelopeId, MessageType, ContentType, TenantId, Body, Headers);

    private static object? DecodeHeader(string? value)
    {
        if (value is null)
        {
            return null;
        }

        return value.StartsWith("base64:", StringComparison.Ordinal)
            ? Convert.FromBase64String(value["base64:".Length..])
            : value;
    }
}
