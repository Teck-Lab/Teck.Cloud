namespace Teck.Cloud.Commerce.Orders.Host.Http.PutCommerceBasket;

/// <summary>Selected basket contents.</summary>
public sealed class BasketSelection
{
    /// <summary>Gets the selected offer.</summary>
    public required string OfferId { get; init; }

    /// <summary>Gets the selected add-ons, which must be present and non-null.</summary>
    public required string[]? AddOnCodes { get; init; }
}
