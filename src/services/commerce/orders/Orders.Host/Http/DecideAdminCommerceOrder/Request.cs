namespace Teck.Cloud.Commerce.Orders.Host.Http.DecideAdminCommerceOrder;

/// <summary>JSON body for DecideAdminCommerceOrder.</summary>
public sealed class DecideAdminCommerceOrderRequest
{
    /// <summary>Gets the approval or rejection decision.</summary>
    public required string Decision { get; init; }

    /// <summary>Gets the reason for the decision.</summary>
    public required string Reason { get; init; }

    /// <summary>Gets the current order revision.</summary>
    public required uint ExpectedRevision { get; init; }
}
