namespace Teck.Cloud.Commerce.Orders.Host.Http.GetAdminCommerceOrder;

/// <summary>Staff payment summary.</summary>
/// <param name="Status">Payment state.</param>
/// <param name="PaidThrough">End of the paid period.</param>
public sealed record PaymentResponse(
    string Status,
    DateTimeOffset? PaidThrough);
