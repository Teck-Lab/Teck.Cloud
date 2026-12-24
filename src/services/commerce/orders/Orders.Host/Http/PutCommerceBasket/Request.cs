namespace Teck.Cloud.Commerce.Orders.Host.Http.PutCommerceBasket;

/// <summary>JSON body for PutCommerceBasket.</summary>
public sealed class PutCommerceBasketRequest
{
    /// <summary>Gets the basket revision to replace.</summary>
    public required uint? ExpectedRevision { get; init; }

    /// <summary>Gets the new selection, or null to empty the basket.</summary>
    public required BasketSelection? Selection { get; init; }
}
