using ErrorOr;
using SharedKernel.Core.CQRS;
using Teck.Cloud.Commerce.Orders.Application.Orders.Ports;
using Teck.Cloud.Commerce.Orders.Application.Orders.Responses;

namespace Teck.Cloud.Commerce.Orders.Application.Orders.Features.ListAdminOrderWorkQueue.V1;

/// <summary>Retrieves one bounded page of eligible actionable orders across assigned active organizations.</summary>
/// <param name="Scope">The resolved staff grant scope.</param>
/// <param name="Status">The canonical queue status filter, or null for all eligible statuses.</param>
/// <param name="MinAgeHours">The inclusive minimum elapsed whole hours, or null when unbounded.</param>
/// <param name="MaxAgeHours">The inclusive maximum elapsed whole hours, or null when unbounded.</param>
/// <param name="Limit">The requested page size, or null when the caller supplied an invalid value.</param>
/// <param name="Cursor">The optional opaque continuation cursor.</param>
public sealed record ListAdminOrderWorkQueueQuery(
    StaffGrantScope Scope,
    string? Status,
    int? MinAgeHours,
    int? MaxAgeHours,
    uint? Limit,
    string? Cursor)
    : IQuery<ErrorOr<QueuePageDto>>;
