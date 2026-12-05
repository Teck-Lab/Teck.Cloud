using System.Text.Json;
using System.Text.Json.Nodes;
using ErrorOr;
using SharedKernel.Core.MultiTenancy;
using SharedKernel.Infrastructure.MultiTenancy;
using Teck.Cloud.Commerce.Contracts;
using Teck.Cloud.Commerce.Orders.Application.Orders.Features.DecideOrder.V1;
using Teck.Cloud.Commerce.Orders.Application.Orders.Features.GetAdminOrder.V1;
using Teck.Cloud.Commerce.Orders.Application.Orders.Features.ListAdminOrders.V1;
using Teck.Cloud.Commerce.Orders.Application.Orders.Features.RecordPlacementEvidence.V1;
using Teck.Cloud.Commerce.Orders.Application.Orders.Responses;
using Teck.Cloud.Commerce.Orders.Domain.Common;
using Wolverine;

namespace Teck.Cloud.Commerce.Orders.Host.Http;

/// <summary>Orders-owned staff HTTP endpoints.</summary>
public static class CommerceAdminHttpEndpoints
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    /// <summary>Maps the staff order endpoints.</summary>
    /// <param name="app">The Orders host.</param>
    public static void MapCommerceAdminHttpEndpoints(this WebApplication app)
    {
        MapList(app);
        MapDetail(app);
        MapDecision(app);
        MapEvidence(app);
    }

    private static void MapList(WebApplication app)
    {
        _ = app.MapGet(
                "/v1/admin/commerce/tenants/{tenantId}/orders",
                async (string tenantId, HttpRequest request, IMessageBus bus, CancellationToken ct) =>
                {
                    var limit = uint.TryParse(request.Query["limit"], out var parsed) ? parsed : 0;
                    var result = await bus.InvokeForTenantAsync<ErrorOr<PagedResultDto<AdminOrderDto>>>(
                        tenantId,
                        new ListAdminOrdersQuery(tenantId, limit, request.Query["cursor"]),
                        ct).ConfigureAwait(false);
                    return result.IsError
                        ? Failure(result.FirstError.Code)
                        : Results.Json(new { items = result.Value.Items.Select(ToAdminView), nextCursor = result.Value.NextCursor }, WebJson);
                })
            .RequireAuthorization(CommerceAuth.OrdersReadPolicy)
            .WithMetadata(OperationScope.AdministrativeTenant("tenantId", CommerceAuth.OrdersReadPolicy))
            .WithName("listAdminCommerceOrders");
    }

    private static void MapDetail(WebApplication app)
    {
        _ = app.MapGet(
                "/v1/admin/commerce/tenants/{tenantId}/orders/{orderId:guid}",
                async (string tenantId, Guid orderId, IMessageBus bus, CancellationToken ct) =>
                {
                    var result = await bus.InvokeForTenantAsync<ErrorOr<AdminOrderDto>>(
                        tenantId,
                        new GetAdminOrderQuery(tenantId, orderId),
                        ct).ConfigureAwait(false);
                    return result.IsError
                        ? Failure(result.FirstError.Code)
                        : Results.Json(ToAdminView(result.Value), WebJson);
                })
            .RequireAuthorization(CommerceAuth.OrdersReadPolicy)
            .WithMetadata(OperationScope.AdministrativeTenant("tenantId", CommerceAuth.OrdersReadPolicy))
            .WithName("getAdminCommerceOrder");
    }

    private static void MapDecision(WebApplication app)
    {
        _ = app.MapPost(
                "/v1/admin/commerce/tenants/{tenantId}/orders/{orderId:guid}/decision",
                async (string tenantId, Guid orderId, HttpRequest request, IMessageBus bus, OperationContext operation, CancellationToken ct) =>
                {
                    var body = await JsonNode.ParseAsync(request.Body, cancellationToken: ct).ConfigureAwait(false);
                    var decision = body?["decision"]?.GetValue<string>();
                    var reason = body?["reason"]?.GetValue<string>()?.Trim();
                    var revision = body?["expectedRevision"]?.GetValue<uint>();
                    if (decision is not ("approve" or "reject") ||
                        string.IsNullOrWhiteSpace(reason) || reason.Length > 512 || revision is not > 0)
                    {
                        return Failure("invalid_request");
                    }

                    var result = await bus.InvokeForTenantAsync<ErrorOr<AdminOrderDto>>(
                        tenantId,
                        new DecideOrderCommand(
                            tenantId,
                            orderId,
                            string.Equals(decision, "approve", StringComparison.Ordinal) ? Decision.Approve : Decision.Reject,
                            reason,
                            revision.Value,
                            operation.ActorId!),
                        ct).ConfigureAwait(false);
                    return result.IsError
                        ? Failure(result.FirstError.Code)
                        : Results.Json(ToAdminView(result.Value), WebJson);
                })
            .RequireAuthorization(CommerceAuth.OrdersDecidePolicy)
            .WithMetadata(OperationScope.AdministrativeTenant("tenantId", CommerceAuth.OrdersDecidePolicy))
            .WithName("decideAdminCommerceOrder");
    }

    private static void MapEvidence(WebApplication app)
    {
        _ = app.MapPost(
                "/v1/admin/commerce/tenants/{tenantId}/orders/{orderId:guid}/placement-evidence",
                async (string tenantId, Guid orderId, HttpRequest request, IMessageBus bus, OperationContext operation, CancellationToken ct) =>
                {
                    var body = await JsonNode.ParseAsync(request.Body, cancellationToken: ct).ConfigureAwait(false);
                    var placementId = body?["placementId"]?.GetValue<string>();
                    var reference = body?["evidenceReference"]?.GetValue<string>()?.Trim();
                    var revision = body?["expectedRevision"]?.GetValue<uint>();
                    if (!Guid.TryParse(placementId, out _) ||
                        string.IsNullOrWhiteSpace(reference) || reference.Length > 512 || revision is not > 0)
                    {
                        return Failure("invalid_request");
                    }

                    var result = await bus.InvokeForTenantAsync<ErrorOr<AdminOrderDto>>(
                        tenantId,
                        new RecordPlacementEvidenceCommand(
                            tenantId,
                            orderId,
                            placementId ?? string.Empty,
                            reference,
                            revision.Value,
                            operation.ActorId!),
                        ct).ConfigureAwait(false);
                    return result.IsError
                        ? Failure(result.FirstError.Code)
                        : Results.Json(ToAdminView(result.Value), WebJson);
                })
            .RequireAuthorization(CommerceAuth.PlacementRecordPolicy)
            .WithMetadata(OperationScope.AdministrativeTenant("tenantId", CommerceAuth.PlacementRecordPolicy))
            .WithName("recordAdminPlacementEvidence");
    }

    private static IResult Failure(string code) => CommerceHttpFailure.Result(code);

    private static object ToAdminView(AdminOrderDto order) => new
    {
        orderId = order.OrderId,
        subscriptionId = order.SubscriptionId,
        tier = order.Tier == Tier.Shared ? "shared" : "dedicated",
        addOnCodes = order.AddOnCodes,
        total = new { amountMinor = order.Total.AmountMinor, currency = order.Total.Currency },
        status = Status(order.Status),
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

    private static string Status(OrderStatus status) => status switch
    {
        OrderStatus.PendingPayment => "pendingPayment",
        OrderStatus.PendingApproval => "pendingApproval",
        OrderStatus.PendingReadiness => "pendingReadiness",
        OrderStatus.Active => "active",
        OrderStatus.Rejected => "rejected",
        OrderStatus.Failed => "failed",
        _ => "pendingPayment",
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
