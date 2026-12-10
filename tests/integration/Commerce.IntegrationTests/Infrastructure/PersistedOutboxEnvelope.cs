using Wolverine;

namespace Commerce.IntegrationTests.Infrastructure;

/// <summary>One committed outbox row mirrored before Wolverine deletes it after sending.</summary>
/// <param name="Id">The persisted envelope identity.</param>
/// <param name="MessageType">The persisted message type alias.</param>
/// <param name="Envelope">The deserialized persisted envelope.</param>
internal sealed record PersistedOutboxEnvelope(Guid Id, string MessageType, Envelope Envelope);
