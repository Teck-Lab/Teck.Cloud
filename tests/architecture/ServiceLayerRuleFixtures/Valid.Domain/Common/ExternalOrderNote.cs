namespace ArchitectureRuleFixtures.Valid.Domain.Common;

/// <summary>Foreign non-event type owned outside the application assembly for negative validator placement fixtures.</summary>
/// <param name="OrderId">The fixture order identifier.</param>
public sealed record ExternalOrderNote(Guid OrderId);
