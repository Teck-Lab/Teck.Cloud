using MemoryPack;

namespace SharedKernel.Infrastructure.UnitTests;

/// <summary>A source-generated MemoryPack message proving the default serializer is binary MemoryPack.</summary>
[MemoryPackable]
internal sealed partial class MemoryPackProbeMessage
{
    /// <summary>Gets or sets a stable identifier.</summary>
    [MemoryPackOrder(0)]
    public Guid Id { get; set; }

    /// <summary>Gets or sets a text payload.</summary>
    [MemoryPackOrder(1)]
    public string Name { get; set; } = string.Empty;
}
