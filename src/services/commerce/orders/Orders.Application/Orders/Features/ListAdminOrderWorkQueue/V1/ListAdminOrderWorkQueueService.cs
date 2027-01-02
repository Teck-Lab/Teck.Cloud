using System.Globalization;
using ErrorOr;
using Teck.Cloud.Commerce.Orders.Application.Orders.Discovery;
using Teck.Cloud.Commerce.Orders.Application.Orders.Mapping;
using Teck.Cloud.Commerce.Orders.Application.Orders.Ports;
using Teck.Cloud.Commerce.Orders.Application.Orders.Responses;
using Wolverine;

namespace Teck.Cloud.Commerce.Orders.Application.Orders.Features.ListAdminOrderWorkQueue.V1;

/// <summary>Merges bounded tenant-scoped work-queue pages into one deterministic authorized page.</summary>
/// <param name="directory">The Keycloak organization directory.</param>
/// <param name="bus">The application message bus.</param>
/// <param name="cursors">The scope-bound discovery cursor codec.</param>
/// <param name="clock">The application clock.</param>
public sealed class ListAdminOrderWorkQueueService(
    IStaffOrganizationDirectory directory,
    IMessageBus bus,
    IStaffDiscoveryCursorCodec cursors,
    TimeProvider clock)
{
    /// <summary>Lists one bounded, filtered, stable page over the effective active authorized organizations.</summary>
    /// <param name="scope">The authenticated cursor identity.</param>
    /// <param name="status">The optional canonical queue status filter.</param>
    /// <param name="minAgeHours">The optional inclusive minimum elapsed whole hours.</param>
    /// <param name="maxAgeHours">The optional inclusive maximum elapsed whole hours.</param>
    /// <param name="limit">The page size from 1 through 100.</param>
    /// <param name="cursor">The optional opaque continuation cursor.</param>
    /// <param name="cancellationToken">Operation cancellation.</param>
    /// <returns>The merged queue page, or a stable error.</returns>
    public Task<ErrorOr<QueuePageDto>> ExecuteAsync(
        StaffCursorIdentity scope,
        string? status,
        int? minAgeHours,
        int? maxAgeHours,
        uint limit,
        string? cursor,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scope);
        return StaffDiscoveryRunner.RunAsync(
            token => ExecuteWithCursorAsync(scope, status, minAgeHours, maxAgeHours, limit, cursor, token),
            cancellationToken);
    }

    private static bool TryParseTimestamp(string value, out DateTimeOffset timestamp) =>
        DateTimeOffset.TryParseExact(
            value,
            "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'",
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out timestamp);

    private Task<ErrorOr<QueuePageDto>> ExecuteWithCursorAsync(
        StaffCursorIdentity scope,
        string? status,
        int? minAgeHours,
        int? maxAgeHours,
        uint limit,
        string? cursor,
        CancellationToken cancellationToken)
    {
        var filter = new StaffQueueFilter(status, minAgeHours, maxAgeHours);
        var referenceTime = clock.GetUtcNow();
        StaffQueueCursorPosition? after = null;
        if (cursor is not null)
        {
            var decoded = cursors.DecodeQueue(scope, filter, limit, cursor);
            if (decoded.IsError)
            {
                return Task.FromResult<ErrorOr<QueuePageDto>>(decoded.FirstError);
            }

            referenceTime = decoded.Value.ReferenceTime;
            after = decoded.Value.Position;
        }

        return ExecuteCoreAsync(scope, filter, referenceTime, after, limit, cancellationToken);
    }

    private async Task<ErrorOr<QueuePageDto>> ExecuteCoreAsync(
        StaffCursorIdentity scope,
        StaffQueueFilter filter,
        DateTimeOffset referenceTime,
        StaffQueueCursorPosition? after,
        uint pageLimit,
        CancellationToken cancellationToken)
    {
        var organizations = await directory.ListActiveAsync(cancellationToken).ConfigureAwait(false);
        if (organizations.IsError)
        {
            return organizations.FirstError;
        }

        if (organizations.Value.Count == 0)
        {
            return new QueuePageDto(Items: [], NextCursor: null);
        }

        var pages = await StaffDiscoveryRunner.RunBoundedAsync(
            organizations.Value,
            (organization, token) => bus.InvokeForTenantAsync<ErrorOr<IReadOnlyList<OrderSummaryDto>>>(
                organization.TenantId,
                new ListAdminOrderWorkQueueTenantQuery(
                    organization.TenantId,
                    filter.Status,
                    filter.MinAgeHours,
                    filter.MaxAgeHours,
                    referenceTime,
                    after,
                    pageLimit),
                token),
            cancellationToken).ConfigureAwait(false);
        return pages.IsError
            ? pages.FirstError
            : BuildPage(scope, filter, referenceTime, pageLimit, organizations.Value, pages.Value);
    }

    private ErrorOr<QueuePageDto> BuildPage(
        StaffCursorIdentity scope,
        StaffQueueFilter filter,
        DateTimeOffset referenceTime,
        uint pageLimit,
        IReadOnlyList<StaffOrganization> organizations,
        IReadOnlyList<IReadOnlyList<OrderSummaryDto>> pages)
    {
        var candidates = new List<QueueCandidate>();
        for (var index = 0; index < organizations.Count; index++)
        {
            var dto = new OrganizationDto(organizations[index].TenantId, organizations[index].DisplayName);
            foreach (var summary in pages[index])
            {
                if (StaffWorkspaceProjection.QueueStatus(summary) is not { } queueStatus
                    || !TryParseTimestamp(summary.CreatedAt, out var createdAt))
                {
                    return StaffDiscoveryRunner.DependencyUnavailable();
                }

                candidates.Add(new QueueCandidate(createdAt, summary.OrderId.ToString("D"), new QueueRowDto(dto, summary, queueStatus)));
            }
        }

        candidates.Sort(static (left, right) =>
        {
            var timeOrder = right.CreatedAt.CompareTo(left.CreatedAt);
            return timeOrder != 0 ? timeOrder : string.CompareOrdinal(left.OrderKey, right.OrderKey);
        });
        var hasMore = candidates.Count > pageLimit;
        var page = candidates.Take((int)pageLimit).Select(static candidate => candidate.Row).ToArray();
        var next = hasMore && candidates.Count > 0
            ? EncodeNext(scope, filter, pageLimit, referenceTime, candidates[(int)pageLimit - 1])
            : null;
        return new QueuePageDto(page, next);
    }

    private string EncodeNext(
        StaffCursorIdentity scope,
        StaffQueueFilter filter,
        uint pageLimit,
        DateTimeOffset referenceTime,
        QueueCandidate last) =>
        cursors.EncodeQueue(
            scope,
            filter,
            pageLimit,
            referenceTime,
            new StaffQueueCursorPosition(last.CreatedAt, last.OrderKey, last.Row.Order.OrderId));

    private sealed record QueueCandidate(DateTimeOffset CreatedAt, string OrderKey, QueueRowDto Row);
}
