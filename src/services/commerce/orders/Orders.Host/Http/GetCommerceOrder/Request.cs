using FastEndpoints;

namespace Teck.Cloud.Commerce.Orders.Host.Http.GetCommerceOrder;

/// <summary>Identifies the order from the customer route.</summary>
public sealed class GetCommerceOrderRequest
{
    /// <summary>Gets or sets the order identifier.</summary>
    [RouteParam]
    public Guid OrderId { get; set; }
}
