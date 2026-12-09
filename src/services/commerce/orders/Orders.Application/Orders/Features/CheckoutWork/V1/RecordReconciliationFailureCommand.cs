using ErrorOr;
using SharedKernel.Core.CQRS;
using SharedKernel.Core.MultiTenancy;
using Teck.Cloud.Commerce.Orders.Application.Orders.Responses;

namespace Teck.Cloud.Commerce.Orders.Application.Orders.Features.CheckoutWork.V1;

/// <summary>Records a sanitized provider work failure and reschedules or abandons the job.</summary>
/// <param name="TenantId">The validated tenant id.</param>
/// <param name="OrderId">The order id.</param>
/// <param name="JobId">The claimed job id.</param>
/// <param name="LeaseToken">The claimed lease token.</param>
/// <param name="Category">The sanitized failure category.</param>
/// <param name="NextDueAt">The next attempt instant.</param>
/// <param name="Abandon">Whether the work must stop automatically.</param>
public sealed record RecordReconciliationFailureCommand(
    string TenantId,
    Guid OrderId,
    Guid JobId,
    Guid LeaseToken,
    string Category,
    DateTimeOffset NextDueAt,
    bool Abandon) : ICommand<ErrorOr<bool>>, ITenantMessage
{
    /// <summary>Gets the resumable lookup-only recovery progress to persist before releasing the lease.</summary>
    public CheckoutRecoveryState? Recovery { get; init; }

    /// <summary>Gets a value indicating whether the provider explicitly vetoed replaying the checkout create.</summary>
    public bool ForbidCheckoutCreate { get; init; }

    /// <summary>
    /// Gets a value indicating whether the checkout create was canceled before
    /// its POST was dispatched, so no provider request can have escaped.
    /// </summary>
    public bool Undispatched { get; init; }
}
