namespace Teck.Cloud.Commerce.Orders.Application.Orders.Checkout;

/// <summary>Serializes checkout intent creation per tenant and subject across processes.</summary>
public interface ICheckoutIntentLock
{
    /// <summary>Acquires the process-independent basket intent lock on the current checkout transaction.</summary>
    /// <param name="tenantId">The validated tenant id.</param>
    /// <param name="subjectId">The authenticated subject.</param>
    /// <param name="cancellationToken">Operation cancellation.</param>
    /// <returns>
    /// A task that completes once the lock is held. The lock remains held until the current checkout transaction
    /// commits or rolls back; do not release it before the receipt and basket changes are persisted.
    /// </returns>
    Task AcquireAsync(string tenantId, string subjectId, CancellationToken cancellationToken);
}
