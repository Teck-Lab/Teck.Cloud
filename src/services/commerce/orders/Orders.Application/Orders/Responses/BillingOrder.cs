namespace Teck.Cloud.Commerce.Orders.Application.Orders.Responses;

/// <summary>The bound order facts needed for provider checkout creation, recovery and reconciliation.</summary>
/// <param name="TenantId">The immutable authenticated tenant identifier.</param>
/// <param name="OrderId">The Orders-owned order identifier, used to derive the stable provider idempotency key.</param>
/// <param name="SubscriptionId">The Orders-owned subscription identifier.</param>
/// <param name="CatalogKey">The selected catalog offer identifier.</param>
/// <param name="Tier">The selected database tier.</param>
/// <param name="Lines">The immutable provider-verified price snapshot.</param>
/// <param name="CheckoutSessionId">The stored provider checkout session binding, if one was persisted.</param>
/// <param name="ProviderSubscriptionId">The stored provider subscription binding, if one was persisted.</param>
/// <param name="RequestedAt">The immutable intent creation time used to bound ambiguous provider creation.</param>
/// <param name="ProviderInvoiceId">The stored provider invoice that currently funds the paid window, if one was persisted.</param>
/// <param name="PaidThrough">The stored paid-period end, if one was persisted.</param>
public sealed record BillingOrder(
    Guid TenantId,
    Guid OrderId,
    Guid SubscriptionId,
    string CatalogKey,
    string Tier,
    IReadOnlyList<BillingVerifiedPriceLine> Lines,
    string? CheckoutSessionId,
    string? ProviderSubscriptionId,
    DateTimeOffset RequestedAt,
    string? ProviderInvoiceId,
    DateTimeOffset? PaidThrough)
{
    /// <summary>Gets the persisted fixed-window recovery scan state, or null before the first recovery attempt.</summary>
    public CheckoutRecoveryState? CheckoutRecovery { get; init; }

    /// <summary>Gets the immutable first provider attempt instant used to bound same-key create recovery, or null before an attempt.</summary>
    public DateTimeOffset? AttemptedAt { get; init; }

    /// <summary>
    /// Gets the durable instant after which no create may be sent. The adapter
    /// caps it at the provider idempotency retention and re-checks it before
    /// every send.
    /// </summary>
    public DateTimeOffset? CreateDeadline { get; init; }

    /// <summary>
    /// Gets the absolute claim lease deadline. The adapter must not start a
    /// send at or after it, because the outcome could no longer be recorded
    /// under the claim that started the attempt.
    /// </summary>
    public DateTimeOffset? DispatchDeadline { get; init; }

    /// <summary>Gets a value indicating whether the provider vetoed replaying the create; recovery is lookup-only.</summary>
    public bool CreateForbidden { get; init; }
}
