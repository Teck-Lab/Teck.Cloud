using SharedKernel.Core.Events;

namespace SharedKernel.Infrastructure.IntegrationTests;

/// <summary>A v1-shaped state exchange probe.</summary>
public sealed class JsonStateProbe : IntegrationEvent
{
    /// <summary>Gets or sets the business identity.</summary>
    public Guid RecordId { get; set; }

    /// <summary>Gets or sets the state value.</summary>
    public string State { get; set; } = string.Empty;

    /// <summary>Gets or sets the desired revision.</summary>
    public uint DesiredRevision { get; set; }
}
