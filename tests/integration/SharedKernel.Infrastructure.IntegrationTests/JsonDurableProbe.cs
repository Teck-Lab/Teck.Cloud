using SharedKernel.Core.Events;
using SharedKernel.Core.MultiTenancy;

namespace SharedKernel.Infrastructure.IntegrationTests;

/// <summary>A v1 JSON-routed integration contract with a durable consumer effect.</summary>
public sealed class JsonDurableProbe : IntegrationEvent, IGlobalMessage
{
    /// <summary>Gets or sets the business identity recorded by the consumer.</summary>
    public Guid RecordId { get; set; }
}
