namespace Teck.Cloud.Commerce.Orders.Application.Orders.Responses;

/// <summary>Stable internal billing adapter failure codes and retention bounds.</summary>
public static class BillingFailureCodes
{
    /// <summary>Required provider configuration is absent or malformed; checkout stays unavailable.</summary>
    public const string InvalidConfiguration = "invalid_configuration";

    /// <summary>The provider could not be reached or returned a transient failure; retry later.</summary>
    public const string ProviderUnavailable = "provider_unavailable";

    /// <summary>The provider rejected a request for a reason other than configuration or ambiguity.</summary>
    public const string ProviderRejected = "provider_rejected";

    /// <summary>A configured recurring price amount, currency, interval, mode or active state did not match.</summary>
    public const string PriceMismatch = "price_mismatch";

    /// <summary>The provider object does not match the stored order, session or subscription binding.</summary>
    public const string BindingMismatch = "binding_mismatch";

    /// <summary>
    /// The server key authenticates as a different provider account than the configured one.
    /// This is account configuration drift, not order binding evidence, so it stays retryable.
    /// </summary>
    public const string ProviderAccountMismatch = "provider_account_mismatch";

    /// <summary>The provider invoice amount does not match the immutable price snapshot.</summary>
    public const string AmountMismatch = "amount_mismatch";

    /// <summary>The provider invoice currency does not match the immutable price snapshot.</summary>
    public const string CurrencyMismatch = "currency_mismatch";

    /// <summary>No unique provider session can be verified; automatic session creation stays stopped.</summary>
    public const string CheckoutUnavailable = "checkout_unavailable";

    /// <summary>The provider authoritatively reports that the checkout session expired.</summary>
    public const string CheckoutExpired = "checkout_expired";

    /// <summary>Lookup-only recovery has not yet conclusively scanned the fixed attempt window.</summary>
    public const string CheckoutRecoveryIncomplete = "checkout_recovery_incomplete";

    /// <summary>Lookup-only recovery found conflicting provider evidence and must not adopt a session.</summary>
    public const string CheckoutConflict = "checkout_conflict";

    /// <summary>Lookup-only recovery conclusively scanned the fixed attempt window without a matching provider session.</summary>
    public const string CheckoutNotFound = "checkout_not_found";

    /// <summary>The provider reports an idempotency key conflict; never issue a fresh key.</summary>
    public const string IdempotencyConflict = "idempotency_conflict";

    /// <summary>The provider explicitly vetoed replaying this checkout create; no later claim may send it again.</summary>
    public const string ProviderReplayForbidden = "provider_replay_forbidden";

    /// <summary>
    /// The checkout create was canceled before its POST was dispatched, so no
    /// provider request can have escaped. The worker may release the order's
    /// expired checkout lease and let a later claim create again.
    /// </summary>
    public const string CreateNotDispatched = "create_not_dispatched";

    /// <summary>
    /// The same-key replay time a checkout create send must still leave before the
    /// provider idempotency retention deadline, covering request/response latency.
    /// </summary>
    public static readonly TimeSpan CreateSafetyMargin = TimeSpan.FromMinutes(5);
}
