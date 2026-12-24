using Teck.Cloud.Commerce.Orders.Host.Http.GetCommerceOrder;

namespace Teck.Cloud.Commerce.Orders.Host.Http.CreateCommerceOrder;

/// <summary>Created order and optional payment redirect.</summary>
/// <param name="Order">Customer-visible order.</param>
/// <param name="CheckoutUrl">Payment redirect, when required.</param>
public sealed record CheckoutResponse(
    CustomerOrderResponse Order,
    string? CheckoutUrl);
