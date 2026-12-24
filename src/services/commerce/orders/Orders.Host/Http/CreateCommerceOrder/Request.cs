using FastEndpoints;

namespace Teck.Cloud.Commerce.Orders.Host.Http.CreateCommerceOrder;

/// <summary>Checkout accepts the UUID only through the Idempotency-Key header.</summary>
public sealed class CreateCommerceOrderRequest
{
    /// <summary>Gets or sets the checkout intent.</summary>
    [FromBody]
    public CheckoutBody? Body { get; set; }

    /// <summary>Gets or sets the caller's idempotency key.</summary>
    [FromHeader("Idempotency-Key", isRequired: true)]
    public string IdempotencyKey { get; set; } = string.Empty;
}
