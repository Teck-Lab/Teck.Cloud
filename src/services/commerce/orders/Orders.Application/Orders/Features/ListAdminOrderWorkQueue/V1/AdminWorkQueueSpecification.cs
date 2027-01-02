using Ardalis.Specification;
using Teck.Cloud.Commerce.Orders.Application.Orders.Ports;
using Teck.Cloud.Commerce.Orders.Application.Orders.ReadModels;
using Teck.Cloud.Commerce.Orders.Domain.Aggregates.Orders;
using Teck.Cloud.Commerce.Orders.Domain.Common;

namespace Teck.Cloud.Commerce.Orders.Application.Orders.Features.ListAdminOrderWorkQueue.V1;

/// <summary>SQL-translated queue eligibility, age, cursor boundary and stable creation ordering.</summary>
public sealed class AdminWorkQueueSpecification : Specification<OrderReadModel>
{
    /// <summary>Initializes a new instance of the <see cref="AdminWorkQueueSpecification"/> class.</summary>
    /// <param name="referenceTime">The reference clock for effective status and age filters.</param>
    /// <param name="status">The canonical queue status filter, or null for all eligible statuses.</param>
    /// <param name="minAgeHours">The inclusive minimum elapsed whole hours, or null when unbounded.</param>
    /// <param name="maxAgeHours">The inclusive maximum elapsed whole hours, or null when unbounded.</param>
    /// <param name="after">The exclusive global cursor boundary, or null for the first page.</param>
    /// <param name="limit">The requested page size from 1 through 100.</param>
    public AdminWorkQueueSpecification(
        DateTimeOffset referenceTime,
        string? status,
        int? minAgeHours,
        int? maxAgeHours,
        StaffQueueCursorPosition? after,
        uint limit)
    {
        var now = referenceTime.ToUniversalTime();
        var proofCutoff = now.Add(-Order.ProofValidity);
        var awaiting = string.Equals(status, StaffWorkspaceProjectionStatus.AwaitingApproval, StringComparison.Ordinal);
        var paidNotReady = string.Equals(status, StaffWorkspaceProjectionStatus.PaidNotReady, StringComparison.Ordinal);
        var activationFailed = string.Equals(status, StaffWorkspaceProjectionStatus.ActivationFailed, StringComparison.Ordinal);
        var any = status is null;
        var pendingAllowed = any || awaiting;
        var approvedAllowed = any || paidNotReady || activationFailed;
        var hasMin = minAgeHours.HasValue;
        var hasMax = maxAgeHours.HasValue;
        var minCutoff = now.AddHours(-(minAgeHours ?? 0));
        var maxCutoffExclusive = now.AddHours(-((maxAgeHours ?? 0) + 1));

        _ = Query.Where(order =>
            order.PaymentStatus == PaymentStatus.Paid
            && order.PaidThrough != null
            && order.PaidThrough > now
            && (
                (pendingAllowed && order.ApprovalStatus == ApprovalStatus.Pending)
                || (approvedAllowed
                    && order.ApprovalStatus == ApprovalStatus.Approved
                    && (
                        ((any || activationFailed)
                            && order.EvidenceRevision > 0
                            && order.FulfillmentStatus == FulfillmentStatus.Failed
                            && order.ProofEvidenceRevision == order.EvidenceRevision)
                        || ((any || paidNotReady)
                            && !(order.EvidenceRevision > 0
                                && order.FulfillmentStatus == FulfillmentStatus.Failed
                                && order.ProofEvidenceRevision == order.EvidenceRevision)
                            && !(order.EvidenceRevision > 0
                                && order.FulfillmentStatus == FulfillmentStatus.Ready
                                && order.ProofEvidenceRevision == order.EvidenceRevision
                                && order.ProofPlacementId == order.EvidencePlacementId
                                && order.ProofObservedAt != null
                                && order.ProofObservedAt <= now
                                && order.ProofObservedAt > proofCutoff
                                && order.DesiredEnabled
                                && order.LicenseState == LicenseState.Active
                                && order.AppliedDesiredRevision == order.DesiredRevision
                                && order.LicenseExpiresAt != null
                                && order.LicenseExpiresAt > now)))))
            && (!hasMin || order.CreatedAt <= minCutoff)
            && (!hasMax || order.CreatedAt > maxCutoffExclusive));

        if (after is { } position)
        {
            var afterCreatedAt = position.CreatedAt.ToUniversalTime();
            _ = Query.Where(order => order.CreatedAt < afterCreatedAt
                || (order.CreatedAt == afterCreatedAt && order.SortKey.CompareTo(position.SortKey) > 0));
        }

        _ = Query.OrderByDescending(order => order.CreatedAt)
            .ThenBy(order => order.SortKey)
            .Take((int)limit + 1);
    }
}
