using SharedKernel.Core.Database;
using Teck.Cloud.Commerce.Contracts;
using Teck.Cloud.Commerce.Orders.Domain.Aggregates.Orders;
using Teck.Cloud.Commerce.Orders.Domain.Common;

namespace Teck.Cloud.Commerce.Orders.Application.Orders.EventHandlers.IntegrationEvents;

/// <summary>Applies a Licensing outcome to the current desired generation only.</summary>
public static class LicenseStateHandler
{
    /// <summary>Applies the durable outcome through the service inbox and generation guard.</summary>
    /// <param name="message">The licensing outcome.</param>
    /// <param name="orders">The tracked order repository.</param>
    /// <param name="unitOfWork">The save boundary.</param>
    /// <param name="clock">The application clock.</param>
    /// <param name="cancellationToken">Delivery cancellation.</param>
    /// <returns>The delivery task.</returns>
    public static Task HandleAsync(
        LicenseStateEvent message,
        IGenericWriteRepository<Order, Guid> orders,
        IUnitOfWork unitOfWork,
        TimeProvider clock,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        return ApplyStateAsync(message, orders, unitOfWork, clock, cancellationToken);
    }

    private static async Task ApplyStateAsync(
        LicenseStateEvent message,
        IGenericWriteRepository<Order, Guid> orders,
        IUnitOfWork unitOfWork,
        TimeProvider clock,
        CancellationToken cancellationToken)
    {
        var order = await orders.LoadForUpdateAsync(message.OrderId, cancellationToken).ConfigureAwait(false);
        if (order is null
            || order.SubscriptionId != message.SubscriptionId
            || order.DesiredRevision != message.DesiredRevision)
        {
            return;
        }

        var state = message.State switch
        {
            CommerceMessaging.ActiveState => LicenseState.Active,
            CommerceMessaging.InactiveState => LicenseState.Inactive,
            _ => throw new InvalidOperationException("Unsupported license state."),
        };
        var applied = order.ApplyLicenseOutcome(
            message.DesiredRevision,
            message.SubscriptionId,
            state,
            message.LicenseRevision,
            message.KeyId,
            message.ExpiresAt,
            clock.GetUtcNow());
        if (applied)
        {
            _ = await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
    }
}
