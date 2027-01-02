using FastEndpoints;

namespace Teck.Cloud.Commerce.Orders.Host.Http.ResolveAdminCommerceOrder;

/// <summary>Route input for resolving an exact order identifier.</summary>
public sealed class OrderLookupRequest
{
    /// <summary>Gets or sets the exact order identifier from the route.</summary>
    [RouteParam]
    public string OrderId { get; set; } = string.Empty;
}
