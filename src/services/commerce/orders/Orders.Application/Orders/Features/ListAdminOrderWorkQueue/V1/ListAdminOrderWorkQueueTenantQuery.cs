using ErrorOr;
using SharedKernel.Core.CQRS;
using SharedKernel.Core.MultiTenancy;
using Teck.Cloud.Commerce.Orders.Application.Orders.Ports;
using Teck.Cloud.Commerce.Orders.Application.Orders.Responses;

namespace Teck.Cloud.Commerce.Orders.Application.Orders.Features.ListAdminOrderWorkQueue.V1;

/// <summary>Reads one bounded tenant-scoped page of eligible actionable orders.</summary>
/// <param name="TenantId">The validated authorized tenant id.</param>
/// <param name="Status">The canonical queue status filter, or null for all eligible statuses.</param>
/// <param name="MinAgeHours">The inclusive minimum elapsed whole hours, or null when unbounded.</param>
/// <param name="MaxAgeHours">The inclusive maximum elapsed whole hours, or null when unbounded.</param>
/// <param name="ReferenceTime">The first-page reference clock used for effective status and age.</param>
/// <param name="After">The exclusive global cursor boundary, or null for the first page.</param>
/// <param name="Limit">The requested page size from 1 through 100.</param>
public sealed record ListAdminOrderWorkQueueTenantQuery(
    string TenantId,
    string? Status,
    int? MinAgeHours,
    int? MaxAgeHours,
    DateTimeOffset ReferenceTime,
    StaffQueueCursorPosition? After,
    uint Limit)
    : IQuery<ErrorOr<IReadOnlyList<OrderSummaryDto>>>, ITenantMessage;
