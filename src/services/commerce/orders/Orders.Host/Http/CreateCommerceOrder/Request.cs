namespace Teck.Cloud.Commerce.Orders.Host.Http.CreateCommerceOrder;

/// <summary>JSON body for CreateCommerceOrder.</summary>
public sealed class CreateCommerceOrderRequest
{
    /// <summary>Gets the basket revision to check out.</summary>
    public required uint? BasketRevision { get; init; }
}
