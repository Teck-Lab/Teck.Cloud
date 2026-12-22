namespace Commerce.IntegrationTests.Infrastructure;

/// <summary>One broker envelope observed from a fan-out capture queue.</summary>
/// <param name="Exchange">The source exchange.</param>
/// <param name="EnvelopeId">The Wolverine delivery identity.</param>
/// <param name="MessageType">The wire message type alias.</param>
/// <param name="ContentType">The wire content type.</param>
/// <param name="TenantId">The decoded tenant-id header.</param>
/// <param name="Body">The wire payload bytes.</param>
/// <param name="Headers">All copied AMQP headers.</param>
internal sealed record CapturedBrokerMessage(
    string Exchange,
    Guid EnvelopeId,
    string? MessageType,
    string? ContentType,
    string? TenantId,
    byte[] Body,
    Dictionary<string, object?> Headers);
