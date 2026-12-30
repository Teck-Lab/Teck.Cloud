namespace ArchitectureRuleFixtures.Valid.Domain.Common;

/// <summary>Shared event type owned outside the application assembly for validator placement fixtures.</summary>
/// <param name="OrderId">The fixture order identifier.</param>
public sealed record ExternalOrderEvent(Guid OrderId);
