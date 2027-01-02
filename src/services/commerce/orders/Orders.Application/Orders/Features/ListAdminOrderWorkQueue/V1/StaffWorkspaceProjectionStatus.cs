namespace Teck.Cloud.Commerce.Orders.Application.Orders.Features.ListAdminOrderWorkQueue.V1;

/// <summary>Canonical work-queue status filter values shared by validation and queries.</summary>
internal static class StaffWorkspaceProjectionStatus
{
    internal const string AwaitingApproval = "awaiting_approval";
    internal const string PaidNotReady = "paid_not_ready";
    internal const string ActivationFailed = "activation_failed";
}
