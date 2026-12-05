namespace Commerce.IntegrationTests.Gateway;

/// <summary>Scripted Orders HTTP page outcome.</summary>
internal abstract record ListOrdersReply
{
    internal static ListOrdersReply Ok(IReadOnlyList<CustomerOrderFixture> items, string? nextCursor) =>
        new Success(items, HasNextCursor: true, nextCursor);

    internal static ListOrdersReply OkWithoutCursor(IReadOnlyList<CustomerOrderFixture> items) =>
        new Success(items, HasNextCursor: false, NextCursor: null);

    internal static ListOrdersReply Problem(int status, string code) => new Failed(status, code);

    internal sealed record Success(IReadOnlyList<CustomerOrderFixture> Items, bool HasNextCursor, string? NextCursor) : ListOrdersReply;

    internal sealed record Failed(int Status, string Code) : ListOrdersReply;
}
