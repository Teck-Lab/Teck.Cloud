namespace Teck.Cloud.Commerce.Orders.Domain.Aggregates.Orders;

/// <summary>The outcome of applying a provider payment observation.</summary>
public enum PaymentObservationOutcome
{
    /// <summary>The observation is not newer than the last applied one; nothing changed.</summary>
    Stale = 0,

    /// <summary>The observation was accepted but the visible payment facts are unchanged.</summary>
    Unchanged = 1,

    /// <summary>The observation was accepted and changed the visible payment facts.</summary>
    Applied = 2,
}
