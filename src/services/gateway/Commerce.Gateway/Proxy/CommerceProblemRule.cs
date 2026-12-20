namespace Teck.Cloud.Commerce.Gateway.Proxy;

/// <summary>One Problem status and code pair declared by a public edge operation.</summary>
public sealed record CommerceProblemRule
{
    /// <summary>Gets the declared HTTP status.</summary>
    public required int Status { get; init; }

    /// <summary>Gets the declared frozen commerce problem code.</summary>
    public required string Code { get; init; }
}
