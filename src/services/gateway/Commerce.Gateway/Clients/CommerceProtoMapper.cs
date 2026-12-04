using Google.Protobuf.WellKnownTypes;
using Riok.Mapperly.Abstractions;
using Teck.Cloud.Commerce.Gateway.Errors;
using Teck.Cloud.Commerce.Gateway.Models;
using LicensingV1 = Teck.Cloud.Commerce.Licensing.V1;
using OrdersV1 = Teck.Cloud.Commerce.Orders.V1;

namespace Teck.Cloud.Commerce.Gateway.Clients;

/// <summary>Generated structural mappings between gRPC contract messages and edge projections.</summary>
[Mapper(
    AutoUserMappings = false,
    PropertyNameMappingStrategy = PropertyNameMappingStrategy.CaseInsensitive,
    RequiredMappingStrategy = RequiredMappingStrategy.Target)]
internal static partial class CommerceProtoMapper
{
    /// <summary>Maps the catalog response, requiring a well-formed server price.</summary>
    /// <param name="response">The Orders response.</param>
    /// <returns>The catalog projection.</returns>
    internal static partial CatalogView ToCatalog(OrdersV1.GetCatalogResponse response);

    /// <summary>Maps one offered add-on.</summary>
    /// <param name="addOn">The Orders add-on.</param>
    /// <returns>The edge add-on.</returns>
    [MapProperty(nameof(OrdersV1.AddOn.Price), nameof(AddOnView.Price), Use = nameof(RequiredAddOnPrice))]
    internal static partial AddOnView ToOfferView(OrdersV1.AddOn? addOn);

    /// <summary>Maps one offered catalog tier.</summary>
    /// <param name="offer">The Orders offer.</param>
    /// <returns>The edge offer.</returns>
    [MapProperty(nameof(OrdersV1.Offer.Tier), nameof(OfferView.Tier), Use = nameof(ToTier))]
    [MapProperty(nameof(OrdersV1.Offer.BasePrice), nameof(OfferView.BasePrice), Use = nameof(RequiredBasePrice))]
    internal static partial OfferView ToOfferView(OrdersV1.Offer? offer);

    /// <summary>Maps the persisted basket, preserving absent selection and total.</summary>
    /// <param name="basket">The Orders basket.</param>
    /// <returns>The edge basket.</returns>
    [MapProperty(nameof(OrdersV1.Basket.Total), nameof(BasketView.Total), Use = nameof(OptionalMoney))]
    internal static partial BasketView ToBasket(OrdersV1.Basket basket);

    /// <summary>Maps one basket selection.</summary>
    /// <param name="selection">The Orders selection.</param>
    /// <returns>The edge selection.</returns>
    internal static partial BasketSelectionView ToBasketSelectionView(OrdersV1.BasketSelection selection);

    /// <summary>Maps one customer order snapshot without a license.</summary>
    /// <param name="order">The Orders order.</param>
    /// <returns>The internal customer snapshot.</returns>
    [MapProperty(nameof(OrdersV1.CustomerOrder.OrderId), nameof(CustomerOrderSnapshot.OrderId), Use = nameof(ParseCustomerOrderId))]
    [MapProperty(nameof(OrdersV1.CustomerOrder.SubscriptionId), nameof(CustomerOrderSnapshot.SubscriptionId), Use = nameof(ParseCustomerSubscriptionId))]
    [MapProperty(nameof(OrdersV1.CustomerOrder.Tier), nameof(CustomerOrderSnapshot.Tier), Use = nameof(ToTier))]
    [MapProperty(nameof(OrdersV1.CustomerOrder.Total), nameof(CustomerOrderSnapshot.Total), Use = nameof(RequiredCustomerTotal))]
    [MapProperty(nameof(OrdersV1.CustomerOrder.Status), nameof(CustomerOrderSnapshot.Status), Use = nameof(ToStatus))]
    [MapProperty(nameof(OrdersV1.CustomerOrder.CreatedAt), nameof(CustomerOrderSnapshot.CreatedAt), Use = nameof(CustomerCreatedAt))]
    [MapProperty(nameof(OrdersV1.CustomerOrder.UpdatedAt), nameof(CustomerOrderSnapshot.UpdatedAt), Use = nameof(CustomerUpdatedAt))]
    [MapPropertyFromSource(nameof(CustomerOrderSnapshot.DesiredRevision), Use = nameof(CustomerDesiredRevision))]
    [MapValue(nameof(CustomerOrderSnapshot.License), Use = nameof(NoLicense))]
    internal static partial CustomerOrderSnapshot ToCustomerSnapshot(OrdersV1.CustomerOrder order);

    /// <summary>Maps one staff order snapshot.</summary>
    /// <param name="order">The Orders order.</param>
    /// <returns>The internal staff snapshot.</returns>
    [MapProperty(nameof(OrdersV1.AdminOrder.OrderId), nameof(AdminOrderSnapshot.OrderId), Use = nameof(ParseAdminOrderId))]
    [MapProperty(nameof(OrdersV1.AdminOrder.SubscriptionId), nameof(AdminOrderSnapshot.SubscriptionId), Use = nameof(ParseAdminSubscriptionId))]
    [MapProperty(nameof(OrdersV1.AdminOrder.Tier), nameof(AdminOrderSnapshot.Tier), Use = nameof(ToTier))]
    [MapProperty(nameof(OrdersV1.AdminOrder.Total), nameof(AdminOrderSnapshot.Total), Use = nameof(RequiredAdminTotal))]
    [MapProperty(nameof(OrdersV1.AdminOrder.Status), nameof(AdminOrderSnapshot.Status), Use = nameof(ToStatus))]
    [MapProperty(nameof(OrdersV1.AdminOrder.CreatedAt), nameof(AdminOrderSnapshot.CreatedAt), Use = nameof(AdminCreatedAt))]
    [MapProperty(nameof(OrdersV1.AdminOrder.UpdatedAt), nameof(AdminOrderSnapshot.UpdatedAt), Use = nameof(AdminUpdatedAt))]
    [MapProperty(nameof(OrdersV1.AdminOrder.Payment), nameof(AdminOrderSnapshot.Payment), Use = nameof(RequiredPayment))]
    [MapProperty(nameof(OrdersV1.AdminOrder.Approval), nameof(AdminOrderSnapshot.Approval), Use = nameof(RequiredApproval))]
    [MapProperty(nameof(OrdersV1.AdminOrder.Fulfillment), nameof(AdminOrderSnapshot.Fulfillment), Use = nameof(RequiredFulfillment))]
    internal static partial AdminOrderSnapshot ToAdminSnapshot(OrdersV1.AdminOrder order);

    /// <summary>Maps one recorded audit entry.</summary>
    /// <param name="entry">The Orders audit entry.</param>
    /// <returns>The edge audit entry.</returns>
    [MapProperty(nameof(OrdersV1.AuditEntry.OrderId), nameof(AuditEntryView.OrderId), Use = nameof(ParseAuditOrderId))]
    [MapProperty(nameof(OrdersV1.AuditEntry.Action), nameof(AuditEntryView.Action), Use = nameof(ToAuditAction))]
    [MapProperty(nameof(OrdersV1.AuditEntry.OccurredAt), nameof(AuditEntryView.OccurredAt), Use = nameof(AuditOccurredAt))]
    [MapPropertyFromSource(nameof(AuditEntryView.Reason), Use = nameof(AuditReason))]
    internal static partial AuditEntryView ToAuditEntryView(OrdersV1.AuditEntry? entry);

    /// <summary>Maps the staff payment facts.</summary>
    /// <param name="payment">The Orders payment.</param>
    /// <returns>The edge payment.</returns>
    [MapProperty(nameof(OrdersV1.Payment.Status), nameof(PaymentView.Status), Use = nameof(ToPaymentStatus))]
    [MapProperty(nameof(OrdersV1.Payment.PaidThrough), nameof(PaymentView.PaidThrough), Use = nameof(PaymentPaidThrough))]
    internal static partial PaymentView ToPaymentView(OrdersV1.Payment payment);

    /// <summary>Maps the staff approval facts.</summary>
    /// <param name="approval">The Orders approval.</param>
    /// <returns>The edge approval.</returns>
    [MapProperty(nameof(OrdersV1.Approval.Status), nameof(ApprovalView.Status), Use = nameof(ToApprovalStatus))]
    [MapPropertyFromSource(nameof(ApprovalView.ActorId), Use = nameof(ApprovalActorId))]
    [MapPropertyFromSource(nameof(ApprovalView.Reason), Use = nameof(ApprovalReason))]
    [MapProperty(nameof(OrdersV1.Approval.OccurredAt), nameof(ApprovalView.OccurredAt), Use = nameof(ApprovalOccurredAt))]
    internal static partial ApprovalView ToApprovalView(OrdersV1.Approval approval);

    /// <summary>Maps the staff fulfillment facts.</summary>
    /// <param name="fulfillment">The Orders fulfillment.</param>
    /// <returns>The edge fulfillment.</returns>
    [MapProperty(nameof(OrdersV1.Fulfillment.Status), nameof(FulfillmentView.Status), Use = nameof(ToFulfillmentStatus))]
    [MapPropertyFromSource(nameof(FulfillmentView.PlacementId), Use = nameof(FulfillmentPlacementId))]
    [MapPropertyFromSource(nameof(FulfillmentView.EvidenceReference), Use = nameof(FulfillmentEvidenceReference))]
    [MapProperty(nameof(OrdersV1.Fulfillment.ObservedAt), nameof(FulfillmentView.ObservedAt), Use = nameof(FulfillmentObservedAt))]
    [MapProperty(nameof(OrdersV1.Fulfillment.FailureCode), nameof(FulfillmentView.FailureCode), Use = nameof(ToFailureCode))]
    internal static partial FulfillmentView ToFulfillmentView(OrdersV1.Fulfillment fulfillment);

    /// <summary>Maps a structurally valid license envelope.</summary>
    /// <param name="license">The validated Licensing envelope.</param>
    /// <returns>The edge license.</returns>
    [MapProperty(nameof(LicensingV1.LicenseEnvelope.ExpiresAt), nameof(LicenseView.ExpiresAt), Use = nameof(LicenseExpiry))]
    internal static partial LicenseView ToLicenseView(LicensingV1.LicenseEnvelope license);

    /// <summary>Maps one confirmed customer snapshot to its edge view.</summary>
    /// <param name="order">The confirmed snapshot.</param>
    /// <returns>The customer view.</returns>
    [MapProperty(nameof(CustomerOrderSnapshot.CreatedAt), nameof(CustomerOrderView.CreatedAt), Use = nameof(FormatInstant))]
    [MapProperty(nameof(CustomerOrderSnapshot.UpdatedAt), nameof(CustomerOrderView.UpdatedAt), Use = nameof(FormatInstant))]
    internal static partial CustomerOrderView ToView(CustomerOrderSnapshot order);

    /// <summary>Maps one staff snapshot to its edge view.</summary>
    /// <param name="order">The staff snapshot.</param>
    /// <returns>The staff view.</returns>
    [MapProperty(nameof(AdminOrderSnapshot.CreatedAt), nameof(AdminOrderView.CreatedAt), Use = nameof(FormatInstant))]
    [MapProperty(nameof(AdminOrderSnapshot.UpdatedAt), nameof(AdminOrderView.UpdatedAt), Use = nameof(FormatInstant))]
    internal static partial AdminOrderView ToView(AdminOrderSnapshot order);

    /// <summary>Maps one edge basket selection request to the wire contract.</summary>
    /// <param name="selection">The requested selection.</param>
    /// <returns>The wire selection.</returns>
    internal static partial OrdersV1.BasketSelection ToBasketSelection(BasketSelectionView selection);

    /// <summary>Maps the basket mutation request, preserving an absent selection.</summary>
    /// <param name="selection">The requested selection, or null to clear.</param>
    /// <param name="expectedRevision">The observed basket revision.</param>
    /// <returns>The wire request.</returns>
    internal static OrdersV1.PutBasketRequest ToPutBasketRequest(BasketSelectionView? selection, uint expectedRevision) =>
        selection is null
            ? new OrdersV1.PutBasketRequest { ExpectedRevision = expectedRevision }
            : ToPutBasketRequestCore(selection, expectedRevision);

    /// <summary>Maps the non-empty basket mutation request.</summary>
    /// <param name="selection">The requested selection.</param>
    /// <param name="expectedRevision">The observed basket revision.</param>
    /// <returns>The wire request.</returns>
    [MapPropertyFromSource(nameof(OrdersV1.PutBasketRequest.Selection), Use = nameof(ToBasketSelection))]
    internal static partial OrdersV1.PutBasketRequest ToPutBasketRequestCore(BasketSelectionView selection, uint expectedRevision);

    /// <summary>Validates and maps the current license response.</summary>
    /// <param name="response">The Licensing response.</param>
    /// <returns>The edge license.</returns>
    /// <exception cref="CommerceDependencyException">The dependency response is missing a valid license envelope.</exception>
    internal static LicenseView ToLicense(LicensingV1.GetCurrentLicenseResponse response)
    {
        ArgumentNullException.ThrowIfNull(response);
        var license = response.License ?? throw Malformed("licensing.get_current_license_response.license");
        return string.IsNullOrWhiteSpace(license.Document) || license.Document.Length > 16384
            || string.IsNullOrWhiteSpace(license.KeyId) || license.KeyId.Length > 64
            || license.Revision == 0
            ? throw Malformed("licensing.license_envelope")
            : ToLicenseView(license);
    }

    private static string ToTier(OrdersV1.Tier tier) => tier switch
    {
        OrdersV1.Tier.Unspecified => throw Malformed("orders.tier"),
        OrdersV1.Tier.Shared => "shared",
        OrdersV1.Tier.Dedicated => "dedicated",
        _ => throw Malformed("orders.tier"),
    };

    private static string ToStatus(OrdersV1.OrderStatus status) => status switch
    {
        OrdersV1.OrderStatus.Unspecified => throw Malformed("orders.order_status"),
        OrdersV1.OrderStatus.PendingPayment => "pendingPayment",
        OrdersV1.OrderStatus.PendingApproval => "pendingApproval",
        OrdersV1.OrderStatus.PendingReadiness => "pendingReadiness",
        OrdersV1.OrderStatus.Active => "active",
        OrdersV1.OrderStatus.Rejected => "rejected",
        OrdersV1.OrderStatus.Failed => "failed",
        _ => throw Malformed("orders.order_status"),
    };

    private static string ToPaymentStatus(OrdersV1.PaymentStatus status) => status switch
    {
        OrdersV1.PaymentStatus.Unspecified => throw Malformed("orders.payment.status"),
        OrdersV1.PaymentStatus.Pending => "pending",
        OrdersV1.PaymentStatus.Paid => "paid",
        _ => throw Malformed("orders.payment.status"),
    };

    private static string ToApprovalStatus(OrdersV1.ApprovalStatus status) => status switch
    {
        OrdersV1.ApprovalStatus.Unspecified => throw Malformed("orders.approval.status"),
        OrdersV1.ApprovalStatus.Pending => "pending",
        OrdersV1.ApprovalStatus.Approved => "approved",
        OrdersV1.ApprovalStatus.Rejected => "rejected",
        _ => throw Malformed("orders.approval.status"),
    };

    private static string ToFulfillmentStatus(OrdersV1.FulfillmentStatus status) => status switch
    {
        OrdersV1.FulfillmentStatus.Unspecified => throw Malformed("orders.fulfillment.status"),
        OrdersV1.FulfillmentStatus.AwaitingEvidence => "awaitingEvidence",
        OrdersV1.FulfillmentStatus.Verifying => "verifying",
        OrdersV1.FulfillmentStatus.Ready => "ready",
        OrdersV1.FulfillmentStatus.Failed => "failed",
        _ => throw Malformed("orders.fulfillment.status"),
    };

    private static string? ToFailureCode(OrdersV1.FulfillmentFailureCode failureCode) => failureCode switch
    {
        OrdersV1.FulfillmentFailureCode.Unspecified => null,
        OrdersV1.FulfillmentFailureCode.BindingMismatch => "binding_mismatch",
        OrdersV1.FulfillmentFailureCode.CapabilityUnavailable => "capability_unavailable",
        OrdersV1.FulfillmentFailureCode.ProbeUnavailable => "probe_unavailable",
        _ => throw Malformed("orders.fulfillment.failure_code"),
    };

    private static string ToAuditAction(OrdersV1.AuditAction action) => action switch
    {
        OrdersV1.AuditAction.Unspecified => throw Malformed("orders.audit_entry.action"),
        OrdersV1.AuditAction.Approve => "approve",
        OrdersV1.AuditAction.Reject => "reject",
        OrdersV1.AuditAction.RecordPlacementEvidence => "recordPlacementEvidence",
        _ => throw Malformed("orders.audit_entry.action"),
    };

    private static MoneyView RequiredBasePrice(OrdersV1.Money? value) =>
        value is null ? throw Malformed("orders.offer.base_price") : ToMoney(value);

    private static MoneyView RequiredAddOnPrice(OrdersV1.Money? value) =>
        value is null ? throw Malformed("orders.add_on.price") : ToMoney(value);

    private static MoneyView RequiredCustomerTotal(OrdersV1.Money? value) =>
        value is null ? throw Malformed("orders.customer_order.total") : ToMoney(value);

    private static MoneyView RequiredAdminTotal(OrdersV1.Money? value) =>
        value is null ? throw Malformed("orders.admin_order.total") : ToMoney(value);

    private static MoneyView? OptionalMoney(OrdersV1.Money? value) => value is null ? null : ToMoney(value);

    private static MoneyView ToMoney(OrdersV1.Money money) =>
        money.AmountMinor is > 0 and <= 9007199254740991 && money.Currency.Length == 3 && money.Currency.All(char.IsAsciiLetterUpper)
            ? new MoneyView(money.AmountMinor, money.Currency)
            : throw Malformed("orders.money");

    private static PaymentView RequiredPayment(OrdersV1.Payment? value) =>
        value is null ? throw Malformed("orders.admin_order.payment") : ToPaymentView(value);

    private static ApprovalView RequiredApproval(OrdersV1.Approval? value) =>
        value is null ? throw Malformed("orders.admin_order.approval") : ToApprovalView(value);

    private static FulfillmentView RequiredFulfillment(OrdersV1.Fulfillment? value) =>
        value is null ? throw Malformed("orders.admin_order.fulfillment") : ToFulfillmentView(value);

    private static Guid ParseCustomerOrderId(string? value) => ParseId(value, "orders.customer_order.order_id");

    private static Guid ParseCustomerSubscriptionId(string? value) => ParseId(value, "orders.customer_order.subscription_id");

    private static Guid ParseAdminOrderId(string? value) => ParseId(value, "orders.admin_order.order_id");

    private static Guid ParseAdminSubscriptionId(string? value) => ParseId(value, "orders.admin_order.subscription_id");

    private static Guid ParseAuditOrderId(string? value) => ParseId(value, "orders.audit_entry.order_id");

    private static Guid ParseId(string? value, string field) =>
        value is not null && Guid.TryParseExact(value, "D", out var id) ? id : throw Malformed(field);

    private static DateTimeOffset CustomerCreatedAt(Timestamp? value) => Instant(value, "orders.customer_order.created_at");

    private static DateTimeOffset CustomerUpdatedAt(Timestamp? value) => Instant(value, "orders.customer_order.updated_at");

    private static DateTimeOffset AdminCreatedAt(Timestamp? value) => Instant(value, "orders.admin_order.created_at");

    private static DateTimeOffset AdminUpdatedAt(Timestamp? value) => Instant(value, "orders.admin_order.updated_at");

    private static string AuditOccurredAt(Timestamp? value) =>
        CommerceTimes.Format(Instant(value, "orders.audit_entry.occurred_at"));

    private static string? PaymentPaidThrough(Timestamp? value) =>
        value is null ? null : CommerceTimes.Format(Instant(value, "orders.payment.paid_through"));

    private static string? ApprovalOccurredAt(Timestamp? value) =>
        value is null ? null : CommerceTimes.Format(Instant(value, "orders.approval.occurred_at"));

    private static string? FulfillmentObservedAt(Timestamp? value) =>
        value is null ? null : CommerceTimes.Format(Instant(value, "orders.fulfillment.observed_at"));

    private static string LicenseExpiry(Timestamp? value) =>
        CommerceTimes.Format(Instant(value, "licensing.license_envelope.expires_at"));

    private static string FormatInstant(DateTimeOffset value) => CommerceTimes.Format(value);

    private static DateTimeOffset Instant(Timestamp? value, string field)
    {
        if (value is null)
        {
            throw Malformed(field);
        }

        try
        {
            return value.ToDateTimeOffset();
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentOutOfRangeException)
        {
            throw Malformed(field, error);
        }
    }

    private static uint? CustomerDesiredRevision(OrdersV1.CustomerOrder order) =>
        order.HasDesiredRevision && order.DesiredRevision is > 0 ? order.DesiredRevision : null;

    private static LicenseView? NoLicense() => null;

    private static string? AuditReason(OrdersV1.AuditEntry entry) =>
        Optional(entry.Reason, entry.HasReason, "orders.audit_entry.reason");

    private static string? ApprovalActorId(OrdersV1.Approval approval) =>
        Optional(approval.ActorId, approval.HasActorId, "orders.approval.actor_id");

    private static string? ApprovalReason(OrdersV1.Approval approval) =>
        Optional(approval.Reason, approval.HasReason, "orders.approval.reason");

    private static Guid? FulfillmentPlacementId(OrdersV1.Fulfillment fulfillment) =>
        fulfillment.HasPlacementId ? ParseId(fulfillment.PlacementId, "orders.fulfillment.placement_id") : null;

    private static string? FulfillmentEvidenceReference(OrdersV1.Fulfillment fulfillment) =>
        Optional(fulfillment.EvidenceReference, fulfillment.HasEvidenceReference, "orders.fulfillment.evidence_reference");

    private static string? Optional(string value, bool present, string field) =>
        present ? RequiredValue(value, field) : null;

    private static string RequiredValue(string value, string field) =>
        string.IsNullOrEmpty(value) ? throw Malformed(field) : value;

    private static CommerceDependencyException Malformed(string field, Exception? innerException = null)
    {
        var message = "The dependency returned a malformed commerce response field: " + field + ".";
        return innerException is null
            ? new CommerceDependencyException(message)
            : new CommerceDependencyException(message, innerException);
    }
}
