using MemoryPack;
using SharedKernel.Core.Events;
using SharedKernel.Core.MultiTenancy;

namespace SharedKernel.Infrastructure.IntegrationTests;

/// <summary>Local domain event.</summary>
[MemoryPackable]
public sealed partial class CreatedLocally : DomainEvent, IGlobalMessage
{
    /// <summary>Gets or sets the record identity.</summary>
    public Guid RecordId { get; set; }
}
