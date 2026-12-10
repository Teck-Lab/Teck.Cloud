namespace Teck.Cloud.Commerce.Orders.Application.Orders.Responses;

/// <summary>
/// Persisted lookup-only checkout recovery state. The window is fixed on the first
/// attempt so a restart resumes the exact provider query instead of rescanning a
/// moving time range.
/// </summary>
/// <param name="WindowStart">The inclusive provider session creation lower bound.</param>
/// <param name="WindowEnd">The inclusive provider session creation upper bound.</param>
/// <param name="Cursor">The provider session page cursor to resume after, or null to start at the newest page.</param>
/// <param name="CandidateSessionId">The single binding-verified session found so far, or null while none matched.</param>
/// <param name="CandidateSubscriptionId">The provider subscription id observed for the candidate or search hit, or null when unknown.</param>
public sealed record CheckoutRecoveryState(
    DateTimeOffset WindowStart,
    DateTimeOffset WindowEnd,
    string? Cursor,
    string? CandidateSessionId,
    string? CandidateSubscriptionId);
