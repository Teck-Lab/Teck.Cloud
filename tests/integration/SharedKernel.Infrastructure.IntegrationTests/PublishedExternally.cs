using MemoryPack;
using SharedKernel.Core.Events;
using SharedKernel.Core.MultiTenancy;

namespace SharedKernel.Infrastructure.IntegrationTests;

/// <summary>Separate external contract.</summary>
[MemoryPackable]
public sealed partial class PublishedExternally : IntegrationEvent, IGlobalMessage
{
    /// <summary>Gets or sets the record identity.</summary>
    public Guid RecordId { get; set; }
}
