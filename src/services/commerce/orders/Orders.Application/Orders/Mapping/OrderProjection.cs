using Teck.Cloud.Commerce.Orders.Application.Orders.Identity;
using Teck.Cloud.Commerce.Orders.Application.Orders.ReadModels;
using Teck.Cloud.Commerce.Orders.Application.Orders.Responses;
using Teck.Cloud.Commerce.Orders.Domain.Aggregates.Baskets;
using Teck.Cloud.Commerce.Orders.Domain.Aggregates.OrderAudit;
using Teck.Cloud.Commerce.Orders.Domain.Aggregates.Orders;
using Teck.Cloud.Commerce.Orders.Domain.Common;

namespace Teck.Cloud.Commerce.Orders.Application.Orders.Mapping;

/// <summary>Projects loaded facts into the Application response contracts.</summary>
internal static class OrderProjection
{
    internal static OrderView From(Order order, OrderProductFamilyHistory familyHistory)
    {
        ArgumentNullException.ThrowIfNull(order);
        ArgumentNullException.ThrowIfNull(familyHistory);
        var view = OrderResponseMapper.ToView(order);
        return view with
        {
            ProductFamilyId = familyHistory.Resolve(view.ProductFamilyId, view.OfferId, view.Tier, view.CreatedAt),
        };
    }

    internal static OrderView From(OrderReadModel order, OrderProductFamilyHistory familyHistory)
    {
        ArgumentNullException.ThrowIfNull(order);
        ArgumentNullException.ThrowIfNull(familyHistory);
        var view = OrderResponseMapper.ToView(order);
        return view with
        {
            ProductFamilyId = familyHistory.Resolve(view.ProductFamilyId, view.OfferId, view.Tier, view.CreatedAt),
        };
    }

    internal static CustomerOrderDto Customer(OrderView view, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(view);
        var status = view.Status(now);
        return new CustomerOrderDto(
            view.Id,
            view.SubscriptionId,
            view.OfferId,
            view.ProductFamilyId,
            view.Tier,
            view.AddOnCodes,
            new MoneyDto(view.TotalAmountMinor, view.Currency),
            status,
            view.Revision,
            view.CreatedAt,
            view.UpdatedAt,
            status == OrderStatus.Active && view.DesiredRevision > 0 ? view.DesiredRevision : null);
    }

    internal static AdminOrderDto Admin(OrderView view, IReadOnlyList<AuditEntryDto> audit, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(view);
        ArgumentNullException.ThrowIfNull(audit);
        var paid = view.IsPaid(now);
        return new AdminOrderDto(
            view.Id,
            view.SubscriptionId,
            view.OfferId,
            view.ProductFamilyId,
            view.Tier,
            view.AddOnCodes,
            new MoneyDto(view.TotalAmountMinor, view.Currency),
            view.Status(now),
            view.Revision,
            view.CreatedAt,
            view.UpdatedAt,
            new PaymentDto(paid ? PaymentStatus.Paid : PaymentStatus.Pending, paid ? view.PaidThrough : null),
            new ApprovalDto(view.ApprovalStatus, view.ApprovalActorId, view.ApprovalReason, view.ApprovalOccurredAt),
            new FulfillmentDto(
                view.ProjectedFulfillment(now),
                view.EvidencePlacementId,
                view.EvidenceReference,
                view.ProjectedObservedAt(now),
                view.ProjectedFailureCode(now)),
            audit);
    }

    internal static AuditEntryDto Audit(OrderAuditEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return OrderResponseMapper.ToAuditEntry(entry);
    }

    internal static AuditEntryDto Audit(OrderAuditReadModel entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return OrderResponseMapper.ToAuditEntry(entry);
    }

    internal static BasketDto Basket(Basket basket)
    {
        ArgumentNullException.ThrowIfNull(basket);
        return OrderResponseMapper.ToBasket(basket);
    }

    internal static BasketDto Basket(BasketReadModel basket)
    {
        ArgumentNullException.ThrowIfNull(basket);
        return OrderResponseMapper.ToBasket(basket);
    }
}
