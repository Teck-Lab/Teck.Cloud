using SharedKernel.Core.Events;

namespace SharedKernel.Infrastructure.IntegrationTests;

/// <summary>A v1-shaped desired exchange probe.</summary>
public sealed class JsonDesiredProbe : IntegrationEvent
{
    /// <summary>Gets or sets the business identity.</summary>
    public Guid RecordId { get; set; }

    /// <summary>Gets or sets the tenant identity.</summary>
    public string TenantId { get; set; } = string.Empty;

    /// <summary>Gets or sets the desired revision.</summary>
    public uint Revision { get; set; }
}
