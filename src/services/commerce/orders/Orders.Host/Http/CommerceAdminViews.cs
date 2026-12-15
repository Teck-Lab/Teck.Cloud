using Teck.Cloud.Commerce.Orders.Application.Orders.Responses;
using Teck.Cloud.Commerce.Orders.Domain.Common;

namespace Teck.Cloud.Commerce.Orders.Host.Http;

/// <summary>Projects staff HTTP responses without leaking application types.</summary>
internal static class CommerceAdminViews
{
    internal static object ToAdminView(AdminOrderDto order) => new
    {
        orderId = order.OrderId,
        subscriptionId = order.SubscriptionId,
        tier = order.Tier == Tier.Shared ? "shared" : "dedicated",
        addOnCodes = order.AddOnCodes,
        total = new { amountMinor = order.Total.AmountMinor, currency = order.Total.Currency },
        status = CommerceHttpViews.Status(order.Status),
        revision = order.Revision,
        createdAt = order.CreatedAt,
        updatedAt = order.UpdatedAt,
        payment = new { status = Payment(order.Payment.Status), paidThrough = order.Payment.PaidThrough },
        approval = new
        {
            status = Approval(order.Approval.Status),
            actorId = order.Approval.ActorId,
            reason = order.Approval.Reason,
            occurredAt = order.Approval.OccurredAt,
        },
        fulfillment = new
        {
            status = Fulfillment(order.Fulfillment.Status),
            placementId = order.Fulfillment.PlacementId,
            evidenceReference = order.Fulfillment.EvidenceReference,
            observedAt = order.Fulfillment.ObservedAt,
            failureCode = FailureCode(order.Fulfillment.FailureCode),
        },
        audit = order.Audit.Select(static entry => new
        {
            orderId = entry.OrderId,
            actorId = entry.ActorId,
            action = AuditActionName(entry.Action),
            reason = entry.Reason,
            occurredAt = entry.OccurredAt,
        }),
    };

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Style", "IDE0066:Use switch expression", Justification = "Unknown numeric enum values must remain safe.")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Style", "IDE0010:Populate switch", Justification = "Unknown numeric enum values must remain safe.")]
    private static string Fulfillment(FulfillmentStatus status)
    {
        switch (status)
        {
            case FulfillmentStatus.Verifying:
                return "verifying";
            case FulfillmentStatus.Ready:
                return "ready";
            case FulfillmentStatus.Failed:
                return "failed";
            default:
                return "awaitingEvidence";
        }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Style", "IDE0066:Use switch expression", Justification = "Unknown numeric enum values must remain safe.")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Style", "IDE0010:Populate switch", Justification = "Unknown numeric enum values must remain safe.")]
    private static string? FailureCode(FulfillmentFailureCode? code)
    {
        switch (code)
        {
            case FulfillmentFailureCode.ProbeUnavailable:
                return "probe_unavailable";
            case FulfillmentFailureCode.BindingMismatch:
                return "binding_mismatch";
            case FulfillmentFailureCode.CapabilityUnavailable:
                return "capability_unavailable";
            default:
                return null;
        }
    }

    private static string Payment(PaymentStatus status) => status == PaymentStatus.Paid ? "paid" : "pending";

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Style", "IDE0066:Use switch expression", Justification = "Unknown numeric enum values must remain safe.")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Style", "IDE0010:Populate switch", Justification = "Unknown numeric enum values must remain safe.")]
    private static string Approval(ApprovalStatus status)
    {
        switch (status)
        {
            case ApprovalStatus.Approved:
                return "approved";
            case ApprovalStatus.Rejected:
                return "rejected";
            default:
                return "pending";
        }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Style", "IDE0066:Use switch expression", Justification = "Unknown numeric enum values must remain safe.")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Style", "IDE0010:Populate switch", Justification = "Unknown numeric enum values must remain safe.")]
    private static string AuditActionName(AuditAction action)
    {
        switch (action)
        {
            case AuditAction.Approve:
                return "approve";
            case AuditAction.Reject:
                return "reject";
            default:
                return "recordPlacementEvidence";
        }
    }
}
