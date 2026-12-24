using FastEndpoints;

namespace Teck.Cloud.Commerce.Orders.Host.Http.Common;

/// <summary>Identifies the order from the authenticated route.</summary>
public sealed class OrderByIdRequest
{
    /// <summary>Gets or sets the order identifier.</summary>
    [RouteParam]
    public Guid OrderId { get; set; }
}
