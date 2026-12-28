using ErrorOr;

namespace Teck.Cloud.Commerce.Orders.Application.Orders.Ports;

/// <summary>Opaque, expiring, scope-bound continuations for bounded staff discovery.</summary>
public interface IStaffDiscoveryCursorCodec
{
    /// <summary>Encodes a search continuation position for the exact principal, grant scope, query and page size.</summary>
    /// <param name="scope">The effective staff grant scope.</param>
    /// <param name="normalizedQuery">The normalized trimmed search query.</param>
    /// <param name="limit">The requested page size.</param>
    /// <param name="position">The last returned organization position.</param>
    /// <returns>The opaque cursor.</returns>
    string EncodeSearch(StaffGrantScope scope, string normalizedQuery, uint limit, StaffSearchCursorPosition position);

    /// <summary>Decodes and validates a search continuation against the exact current context.</summary>
    /// <param name="scope">The effective staff grant scope.</param>
    /// <param name="normalizedQuery">The normalized trimmed search query.</param>
    /// <param name="limit">The requested page size.</param>
    /// <param name="cursor">The opaque cursor supplied by the caller.</param>
    /// <returns>The bound position, or a stable invalid_request error.</returns>
    ErrorOr<StaffSearchCursorPosition> DecodeSearch(StaffGrantScope scope, string normalizedQuery, uint limit, string cursor);

    /// <summary>Encodes a work-queue continuation for the exact principal, grant scope, filters, page size and reference clock.</summary>
    /// <param name="scope">The effective staff grant scope.</param>
    /// <param name="filter">The normalized work-queue filters.</param>
    /// <param name="limit">The requested page size.</param>
    /// <param name="referenceTime">The first-page reference clock.</param>
    /// <param name="position">The last returned order position.</param>
    /// <returns>The opaque cursor.</returns>
    string EncodeQueue(
        StaffGrantScope scope,
        StaffQueueFilter filter,
        uint limit,
        DateTimeOffset referenceTime,
        StaffQueueCursorPosition position);

    /// <summary>Decodes and validates a work-queue continuation against the exact current context.</summary>
    /// <param name="scope">The effective staff grant scope.</param>
    /// <param name="filter">The normalized work-queue filters.</param>
    /// <param name="limit">The requested page size.</param>
    /// <param name="cursor">The opaque cursor supplied by the caller.</param>
    /// <returns>The bound first-page clock and order position, or a stable invalid_request error.</returns>
    ErrorOr<(DateTimeOffset ReferenceTime, StaffQueueCursorPosition Position)> DecodeQueue(
        StaffGrantScope scope,
        StaffQueueFilter filter,
        uint limit,
        string cursor);
}
