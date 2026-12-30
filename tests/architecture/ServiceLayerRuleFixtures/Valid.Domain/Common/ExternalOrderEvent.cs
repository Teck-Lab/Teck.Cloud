using SharedKernel.Core.Events;

namespace ArchitectureRuleFixtures.Valid.Domain.Common;

/// <summary>Shared integration event owned outside the application assembly for validator placement fixtures.</summary>
/// <param name="OrderId">The fixture order identifier.</param>
public sealed record ExternalOrderEvent(Guid OrderId) : IIntegrationEvent
{
    /// <inheritdoc/>
    public Guid Id { get; init; } = Guid.NewGuid();

    /// <inheritdoc/>
    public DateTime CreatedOn { get; init; } = DateTime.UtcNow;

    /// <inheritdoc/>
    public IDictionary<string, string> MetaData { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);
}
