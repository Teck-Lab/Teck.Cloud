namespace Commerce.IntegrationTests.Gateway;

/// <summary>Scripted Orders HTTP detail outcome.</summary>
internal abstract record CustomerOrderReply
{
    internal static CustomerOrderReply Ok(CustomerOrderFixture order) => new Success(order);

    internal static CustomerOrderReply Problem(int status, string code) => new Failed(status, code);

    internal sealed record Success(CustomerOrderFixture Order) : CustomerOrderReply;

    internal sealed record Failed(int Status, string Code) : CustomerOrderReply;
}
