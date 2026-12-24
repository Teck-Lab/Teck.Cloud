namespace Teck.Cloud.Commerce.Orders.Host.Http.CreateCommerceOrder;

/// <summary>Strict JSON body for checkout.</summary>
public sealed class CheckoutBody
{
    /// <summary>Gets the basket revision to check out.</summary>
    public required uint? BasketRevision { get; init; }
}
