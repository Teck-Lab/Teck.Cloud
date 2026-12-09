namespace Teck.Cloud.Commerce.Orders.Application.Orders.Responses;

/// <summary>A binding-verified hosted checkout session or the reason no URL is available.</summary>
/// <param name="Status">Whether a usable checkout URL exists.</param>
/// <param name="ProviderSessionId">The provider checkout session identifier when known.</param>
/// <param name="CheckoutUrl">The absolute HTTPS hosted checkout URL, only when <paramref name="Status"/> is <see cref="BillingCheckoutStatus.Created"/>.</param>
/// <param name="Mode">The configured provider mode.</param>
/// <param name="AccountId">The configured provider account identifier when available.</param>
/// <param name="ExpiresAt">The provider session expiry when known.</param>
/// <param name="FailureCode">A stable lowercase failure code, null on success.</param>
public sealed record BillingCheckout(
    BillingCheckoutStatus Status,
    string? ProviderSessionId,
    string? CheckoutUrl,
    BillingProviderMode Mode,
    string? AccountId,
    DateTimeOffset? ExpiresAt,
    string? FailureCode)
{
    /// <summary>Gets the fixed-window recovery progress that must be persisted before the next attempt.</summary>
    public CheckoutRecoveryState? Recovery { get; init; }

    /// <summary>
    /// Gets a value indicating whether the provider explicitly vetoed replaying
    /// this create. No later claim may POST the same create again; recovery is
    /// lookup-only.
    /// </summary>
    public bool ReplayForbidden { get; init; }
}
