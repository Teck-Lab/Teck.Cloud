using Google.Protobuf.WellKnownTypes;
using Riok.Mapperly.Abstractions;
using Teck.Cloud.Commerce.Orders.Application.Baskets.Features.PutBasket.V1;
using Teck.Cloud.Commerce.Orders.Application.Orders.Features.CheckCurrentEntitlement.V1;
using Teck.Cloud.Commerce.Orders.Application.Orders.Features.CreateOrder.V1;
using Teck.Cloud.Commerce.Orders.Application.Orders.Features.DecideOrder.V1;
using Teck.Cloud.Commerce.Orders.Application.Orders.Features.GetAdminOrder.V1;
using Teck.Cloud.Commerce.Orders.Application.Orders.Features.GetCustomerOrder.V1;
using Teck.Cloud.Commerce.Orders.Application.Orders.Features.ListAdminOrders.V1;
using Teck.Cloud.Commerce.Orders.Application.Orders.Features.ListCustomerOrders.V1;
using Teck.Cloud.Commerce.Orders.Application.Orders.Features.RecordPlacementEvidence.V1;
using Teck.Cloud.Commerce.Orders.Application.Orders.Responses;
using Teck.Cloud.Commerce.Orders.Domain.Common;

namespace Teck.Cloud.Commerce.Orders.Host.Grpc;

/// <summary>Generated structural mappings between Application contracts and the frozen Orders protobuf messages.</summary>
[Mapper(
    AutoUserMappings = false,
    AllowNullPropertyAssignment = false,
    PropertyNameMappingStrategy = PropertyNameMappingStrategy.CaseInsensitive,
    RequiredMappingStrategy = RequiredMappingStrategy.Target)]
internal static partial class OrdersProtoMapper
{
    /// <summary>Maps money to the wire contract.</summary>
    /// <param name="value">The application money.</param>
    /// <returns>The wire money.</returns>
    internal static partial V1.Money ToProto(MoneyDto value);

    /// <summary>Maps one catalog add-on to the wire contract.</summary>
    /// <param name="value">The application add-on.</param>
    /// <returns>The wire add-on.</returns>
    internal static partial V1.AddOn ToProto(AddOnDto value);

    /// <summary>Maps one catalog offer to the wire contract.</summary>
    /// <param name="value">The application offer.</param>
    /// <returns>The wire offer.</returns>
    [MapProperty(nameof(OfferDto.Tier), nameof(V1.Offer.Tier), Use = nameof(ToWireTier))]
    internal static partial V1.Offer ToProto(OfferDto value);

    /// <summary>Maps one basket selection to the wire contract.</summary>
    /// <param name="value">The application selection.</param>
    /// <returns>The wire selection.</returns>
    internal static partial V1.BasketSelection ToProto(BasketSelectionDto value);

    /// <summary>Maps the basket to the wire contract, preserving an absent selection or total.</summary>
    /// <param name="value">The application basket.</param>
    /// <returns>The wire basket.</returns>
    internal static partial V1.Basket ToProto(BasketDto value);

    /// <summary>Maps the customer order to the wire contract; Orders never supplies a license.</summary>
    /// <param name="value">The application order.</param>
    /// <returns>The wire customer order.</returns>
    [MapProperty(nameof(CustomerOrderDto.OrderId), nameof(V1.CustomerOrder.OrderId), Use = nameof(ToWireId))]
    [MapProperty(nameof(CustomerOrderDto.SubscriptionId), nameof(V1.CustomerOrder.SubscriptionId), Use = nameof(ToWireId))]
    [MapProperty(nameof(CustomerOrderDto.Tier), nameof(V1.CustomerOrder.Tier), Use = nameof(ToWireTier))]
    [MapProperty(nameof(CustomerOrderDto.Status), nameof(V1.CustomerOrder.Status), Use = nameof(ToWireStatus))]
    [MapProperty(nameof(CustomerOrderDto.CreatedAt), nameof(V1.CustomerOrder.CreatedAt), Use = nameof(ToWireTimestamp))]
    [MapProperty(nameof(CustomerOrderDto.UpdatedAt), nameof(V1.CustomerOrder.UpdatedAt), Use = nameof(ToWireTimestamp))]
    [MapperIgnoreTarget(nameof(V1.CustomerOrder.License))]
    internal static partial V1.CustomerOrder ToProto(CustomerOrderDto value);

    /// <summary>Maps the staff order to the wire contract.</summary>
    /// <param name="value">The application order.</param>
    /// <returns>The wire staff order.</returns>
    [MapProperty(nameof(AdminOrderDto.OrderId), nameof(V1.AdminOrder.OrderId), Use = nameof(ToWireId))]
    [MapProperty(nameof(AdminOrderDto.SubscriptionId), nameof(V1.AdminOrder.SubscriptionId), Use = nameof(ToWireId))]
    [MapProperty(nameof(AdminOrderDto.Tier), nameof(V1.AdminOrder.Tier), Use = nameof(ToWireTier))]
    [MapProperty(nameof(AdminOrderDto.Status), nameof(V1.AdminOrder.Status), Use = nameof(ToWireStatus))]
    [MapProperty(nameof(AdminOrderDto.CreatedAt), nameof(V1.AdminOrder.CreatedAt), Use = nameof(ToWireTimestamp))]
    [MapProperty(nameof(AdminOrderDto.UpdatedAt), nameof(V1.AdminOrder.UpdatedAt), Use = nameof(ToWireTimestamp))]
    internal static partial V1.AdminOrder ToProto(AdminOrderDto value);

    /// <summary>Maps the payment facts to the wire contract.</summary>
    /// <param name="value">The payment projection.</param>
    /// <returns>The wire payment.</returns>
    [MapProperty(nameof(PaymentDto.Status), nameof(V1.Payment.Status), Use = nameof(ToWirePaymentStatus))]
    [MapProperty(nameof(PaymentDto.PaidThrough), nameof(V1.Payment.PaidThrough), Use = nameof(ToWireOptionalTimestamp))]
    internal static partial V1.Payment ToProto(PaymentDto value);

    /// <summary>Maps the approval facts to the wire contract.</summary>
    /// <param name="value">The approval projection.</param>
    /// <returns>The wire approval.</returns>
    [MapProperty(nameof(ApprovalDto.Status), nameof(V1.Approval.Status), Use = nameof(ToWireApprovalStatus))]
    [MapProperty(nameof(ApprovalDto.OccurredAt), nameof(V1.Approval.OccurredAt), Use = nameof(ToWireOptionalTimestamp))]
    internal static partial V1.Approval ToProto(ApprovalDto value);

    /// <summary>Maps the fulfillment facts to the wire contract.</summary>
    /// <param name="value">The fulfillment projection.</param>
    /// <returns>The wire fulfillment.</returns>
    [MapProperty(nameof(FulfillmentDto.Status), nameof(V1.Fulfillment.Status), Use = nameof(ToWireFulfillmentStatus))]
    [MapProperty(nameof(FulfillmentDto.FailureCode), nameof(V1.Fulfillment.FailureCode), Use = nameof(ToWireFailureCode))]
    [MapProperty(nameof(FulfillmentDto.ObservedAt), nameof(V1.Fulfillment.ObservedAt), Use = nameof(ToWireOptionalTimestamp))]
    internal static partial V1.Fulfillment ToProto(FulfillmentDto value);

    /// <summary>Maps one audit entry to the wire contract.</summary>
    /// <param name="value">The audit projection.</param>
    /// <returns>The wire audit entry.</returns>
    [MapProperty(nameof(AuditEntryDto.OrderId), nameof(V1.AuditEntry.OrderId), Use = nameof(ToWireId))]
    [MapProperty(nameof(AuditEntryDto.Action), nameof(V1.AuditEntry.Action), Use = nameof(ToWireAuditAction))]
    [MapProperty(nameof(AuditEntryDto.OccurredAt), nameof(V1.AuditEntry.OccurredAt), Use = nameof(ToWireTimestamp))]
    internal static partial V1.AuditEntry ToProto(AuditEntryDto value);

    /// <summary>Maps a catalog list to its response envelope.</summary>
    /// <param name="offers">The application offers.</param>
    /// <returns>The populated response.</returns>
    internal static V1.GetCatalogResponse ToCatalogResponse(IReadOnlyList<OfferDto> offers)
    {
        ArgumentNullException.ThrowIfNull(offers);
        var response = new V1.GetCatalogResponse();
        response.Offers.AddRange(offers.Select(ToProto));
        return response;
    }

    /// <summary>Maps the checkout result to the create-order response.</summary>
    /// <param name="value">The checkout result.</param>
    /// <returns>The wire response.</returns>
    internal static partial V1.CreateOrderResponse ToResponse(CheckoutResultDto value);

    /// <summary>Maps one customer order page to its response envelope.</summary>
    /// <param name="value">The application page.</param>
    /// <returns>The wire response.</returns>
    internal static partial V1.ListCustomerOrdersResponse ToResponse(PagedResultDto<CustomerOrderDto> value);

    /// <summary>Maps one customer order detail to its response envelope.</summary>
    /// <param name="value">The application order.</param>
    /// <returns>The wire response.</returns>
    [MapPropertyFromSource(nameof(V1.GetCustomerOrderResponse.Order))]
    internal static partial V1.GetCustomerOrderResponse ToResponse(CustomerOrderDto value);

    /// <summary>Maps one staff order page to its response envelope.</summary>
    /// <param name="value">The application page.</param>
    /// <returns>The wire response.</returns>
    internal static partial V1.ListAdminOrdersResponse ToResponse(PagedResultDto<AdminOrderDto> value);

    /// <summary>Maps one staff order detail to its response envelope.</summary>
    /// <param name="value">The application order.</param>
    /// <returns>The wire response.</returns>
    [MapPropertyFromSource(nameof(V1.GetAdminOrderResponse.Order))]
    internal static partial V1.GetAdminOrderResponse ToResponse(AdminOrderDto value);

    /// <summary>Maps the entitlement check result to its response envelope.</summary>
    /// <param name="value">The application result.</param>
    /// <returns>The wire response.</returns>
    internal static partial V1.CheckCurrentEntitlementResponse ToResponse(EntitlementCheckDto value);

    /// <summary>Maps the decided staff order to its response envelope.</summary>
    /// <param name="value">The application order.</param>
    /// <returns>The wire response.</returns>
    [MapPropertyFromSource(nameof(V1.DecideOrderResponse.Order))]
    internal static partial V1.DecideOrderResponse ToDecisionResponse(AdminOrderDto value);

    /// <summary>Maps the recorded evidence order to its response envelope.</summary>
    /// <param name="value">The application order.</param>
    /// <returns>The wire response.</returns>
    [MapPropertyFromSource(nameof(V1.RecordPlacementEvidenceResponse.Order))]
    internal static partial V1.RecordPlacementEvidenceResponse ToPlacementEvidenceResponse(AdminOrderDto value);

    /// <summary>Maps the validated basket request to its command.</summary>
    /// <param name="request">The wire request.</param>
    /// <param name="tenantId">The trusted tenant.</param>
    /// <param name="subjectId">The authenticated subject.</param>
    /// <param name="addOnCodes">The copied selection codes, or an empty list when no selection is present.</param>
    /// <returns>The application command.</returns>
    [MapPropertyFromSource(nameof(PutBasketCommand.OfferId), Use = nameof(ToCommandOfferId))]
    internal static partial PutBasketCommand ToCommand(
        V1.PutBasketRequest request,
        string tenantId,
        string subjectId,
        IReadOnlyList<string> addOnCodes);

    /// <summary>Maps the checkout request to its command.</summary>
    /// <param name="request">The wire request.</param>
    /// <param name="tenantId">The trusted tenant.</param>
    /// <param name="subjectId">The authenticated subject.</param>
    /// <returns>The application command.</returns>
    internal static partial CreateOrderCommand ToCommand(V1.CreateOrderRequest request, string tenantId, string subjectId);

    /// <summary>Maps the validated decision request to its command.</summary>
    /// <param name="request">The wire request.</param>
    /// <param name="tenantId">The trusted tenant.</param>
    /// <param name="orderId">The validated order id.</param>
    /// <param name="decision">The validated decision.</param>
    /// <param name="actorId">The authenticated staff subject.</param>
    /// <returns>The application command.</returns>
    internal static partial DecideOrderCommand ToCommand(
        V1.DecideOrderRequest request,
        string tenantId,
        Guid orderId,
        Decision decision,
        string actorId);

    /// <summary>Maps the validated placement-evidence request to its command.</summary>
    /// <param name="request">The wire request.</param>
    /// <param name="tenantId">The trusted tenant.</param>
    /// <param name="orderId">The validated order id.</param>
    /// <param name="actorId">The authenticated staff subject.</param>
    /// <returns>The application command.</returns>
    internal static partial RecordPlacementEvidenceCommand ToCommand(
        V1.RecordPlacementEvidenceRequest request,
        string tenantId,
        Guid orderId,
        string actorId);

    /// <summary>Maps the customer page request to its query.</summary>
    /// <param name="request">The wire request.</param>
    /// <param name="tenantId">The trusted tenant.</param>
    /// <param name="subjectId">The authenticated subject.</param>
    /// <returns>The application query.</returns>
    [MapPropertyFromSource(nameof(ListCustomerOrdersQuery.Cursor), Use = nameof(ToCustomerPageCursor))]
    internal static partial ListCustomerOrdersQuery ToQuery(V1.ListCustomerOrdersRequest request, string tenantId, string subjectId);

    /// <summary>Maps the staff page request to its query.</summary>
    /// <param name="request">The wire request.</param>
    /// <param name="tenantId">The trusted tenant.</param>
    /// <returns>The application query.</returns>
    [MapPropertyFromSource(nameof(ListAdminOrdersQuery.Cursor), Use = nameof(ToAdminPageCursor))]
    internal static partial ListAdminOrdersQuery ToQuery(V1.ListAdminOrdersRequest request, string tenantId);

    /// <summary>Maps the customer detail request to its query.</summary>
    /// <param name="request">The wire request.</param>
    /// <param name="tenantId">The trusted tenant.</param>
    /// <param name="subjectId">The authenticated subject.</param>
    /// <param name="orderId">The validated order id.</param>
    /// <returns>The application query.</returns>
    internal static partial GetCustomerOrderQuery ToQuery(V1.GetCustomerOrderRequest request, string tenantId, string subjectId, Guid orderId);

    /// <summary>Maps the staff detail request to its query.</summary>
    /// <param name="request">The wire request.</param>
    /// <param name="tenantId">The trusted tenant.</param>
    /// <param name="orderId">The validated order id.</param>
    /// <returns>The application query.</returns>
    internal static partial GetAdminOrderQuery ToQuery(V1.GetAdminOrderRequest request, string tenantId, Guid orderId);

    /// <summary>Maps the validated entitlement request to its query.</summary>
    /// <param name="request">The wire request.</param>
    /// <param name="tenantId">The trusted tenant.</param>
    /// <param name="orderId">The validated order id.</param>
    /// <param name="subscriptionId">The validated subscription id.</param>
    /// <returns>The application query.</returns>
    internal static partial CheckCurrentEntitlementQuery ToQuery(
        V1.CheckCurrentEntitlementRequest request,
        string tenantId,
        Guid orderId,
        Guid subscriptionId);

    private static string ToWireId(Guid id) => id.ToString("D");

    private static V1.Tier ToWireTier(Tier tier) =>
        tier == Tier.Dedicated ? V1.Tier.Dedicated : V1.Tier.Shared;

    private static V1.OrderStatus ToWireStatus(OrderStatus status) => status switch
    {
        OrderStatus.PendingPayment => V1.OrderStatus.PendingPayment,
        OrderStatus.PendingApproval => V1.OrderStatus.PendingApproval,
        OrderStatus.PendingReadiness => V1.OrderStatus.PendingReadiness,
        OrderStatus.Active => V1.OrderStatus.Active,
        OrderStatus.Rejected => V1.OrderStatus.Rejected,
        OrderStatus.Failed => V1.OrderStatus.Failed,
        _ => V1.OrderStatus.Unspecified,
    };

    private static V1.PaymentStatus ToWirePaymentStatus(PaymentStatus status) =>
        status == PaymentStatus.Paid ? V1.PaymentStatus.Paid : V1.PaymentStatus.Pending;

    private static V1.ApprovalStatus ToWireApprovalStatus(ApprovalStatus status) => status switch
    {
        ApprovalStatus.Pending => V1.ApprovalStatus.Pending,
        ApprovalStatus.Approved => V1.ApprovalStatus.Approved,
        ApprovalStatus.Rejected => V1.ApprovalStatus.Rejected,
        _ => V1.ApprovalStatus.Pending,
    };

    private static V1.FulfillmentStatus ToWireFulfillmentStatus(FulfillmentStatus status) => status switch
    {
        FulfillmentStatus.AwaitingEvidence => V1.FulfillmentStatus.AwaitingEvidence,
        FulfillmentStatus.Verifying => V1.FulfillmentStatus.Verifying,
        FulfillmentStatus.Ready => V1.FulfillmentStatus.Ready,
        FulfillmentStatus.Failed => V1.FulfillmentStatus.Failed,
        _ => V1.FulfillmentStatus.Unspecified,
    };

    private static V1.FulfillmentFailureCode ToWireFailureCode(FulfillmentFailureCode? code) => code switch
    {
        FulfillmentFailureCode.BindingMismatch => V1.FulfillmentFailureCode.BindingMismatch,
        FulfillmentFailureCode.CapabilityUnavailable => V1.FulfillmentFailureCode.CapabilityUnavailable,
        FulfillmentFailureCode.ProbeUnavailable => V1.FulfillmentFailureCode.ProbeUnavailable,
        _ => V1.FulfillmentFailureCode.Unspecified,
    };

    private static V1.AuditAction ToWireAuditAction(AuditAction action) => action switch
    {
        AuditAction.Approve => V1.AuditAction.Approve,
        AuditAction.Reject => V1.AuditAction.Reject,
        AuditAction.RecordPlacementEvidence => V1.AuditAction.RecordPlacementEvidence,
        _ => V1.AuditAction.Unspecified,
    };

    private static Timestamp ToWireTimestamp(DateTimeOffset value) => Timestamp.FromDateTimeOffset(value);

    private static Timestamp ToWireOptionalTimestamp(DateTimeOffset? value) =>
        value is { } instant ? Timestamp.FromDateTimeOffset(instant) : null!;

    private static string? ToCommandOfferId(V1.PutBasketRequest request) => request.Selection?.OfferId;

    private static string? ToCustomerPageCursor(V1.ListCustomerOrdersRequest request) =>
        request.HasCursor ? request.Cursor : null;

    private static string? ToAdminPageCursor(V1.ListAdminOrdersRequest request) =>
        request.HasCursor ? request.Cursor : null;
}
