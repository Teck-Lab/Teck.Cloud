namespace Commerce.IntegrationTests.Gateway;

/// <summary>Scripted Orders HTTP checkout outcome for the same-intent replay.</summary>
internal abstract record CreateOrderReply
{
    internal static CreateOrderReply Ok(CustomerOrderFixture order, bool hasCheckoutUrl, string? checkoutUrl) =>
        new Success(order, hasCheckoutUrl, checkoutUrl);

    internal static CreateOrderReply Problem(int status, string code) => new Failed(status, code);

    internal sealed record Success(CustomerOrderFixture Order, bool HasCheckoutUrl, string? CheckoutUrl) : CreateOrderReply;

    internal sealed record Failed(int Status, string Code) : CreateOrderReply;
}
