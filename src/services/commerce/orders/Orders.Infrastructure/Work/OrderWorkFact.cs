namespace Teck.Cloud.Commerce.Orders.Infrastructure.Work;

/// <summary>Read-only order facts needed by provider workers.</summary>
/// <param name="OrderId">The order id.</param>
/// <param name="TenantId">The tenant id.</param>
/// <param name="SubscriptionId">The subscription id.</param>
/// <param name="OfferId">The catalog offer id.</param>
/// <param name="Tier">The stored tier value.</param>
/// <param name="AddOnCodesCsv">The canonical add-on codes.</param>
/// <param name="CatalogPriceSnapshot">The immutable catalog price request snapshot.</param>
/// <param name="VerifiedPriceSnapshot">The verified provider price snapshot.</param>
/// <param name="SessionId">The bound provider session id.</param>
/// <param name="ProviderSubscriptionId">The verified provider subscription id.</param>
/// <param name="CheckoutRequestedAt">The immutable first checkout instant.</param>
/// <param name="CheckoutCreateAttempts">The provider creation attempts started.</param>
/// <param name="PaymentStatus">The stored payment status value.</param>
/// <param name="PaidThrough">The stored paid-period end.</param>
/// <param name="ApprovalStatus">The stored approval status value.</param>
/// <param name="DesiredEnabled">Whether a desired generation enables entitlement.</param>
/// <param name="DesiredNotAfter">The current desired validity end.</param>
/// <param name="DesiredRevision">The current desired generation.</param>
/// <param name="CheckoutExpiresAt">The stored provider checkout expiry, or null for legacy bindings.</param>
/// <param name="ProviderInvoiceId">The stored provider invoice that currently funds the paid window.</param>
/// <param name="PaymentObservedAt">The last committed payment observation watermark.</param>
/// <param name="PaymentFenceVersion">The committed database payment fence version.</param>
/// <param name="CheckoutRecoveryWindowStart">The fixed recovery window start, or null before the first attempt.</param>
/// <param name="CheckoutRecoveryWindowEnd">The fixed recovery window end, or null before the first attempt.</param>
/// <param name="CheckoutRecoveryCursor">The provider session page cursor to resume after, or null.</param>
/// <param name="CheckoutRecoverySessionId">The binding-verified recovery candidate session, or null.</param>
/// <param name="CheckoutRecoverySubscriptionId">The provider subscription id observed for the candidate, or null.</param>
/// <param name="LastCheckoutAttemptAt">The last durable provider create attempt instant, or null before any attempt.</param>
/// <param name="CheckoutCreateForbiddenAt">The durable instant the provider vetoed replaying the create, or null while replay is allowed.</param>
/// <param name="CheckoutCreateDeadline">The fixed checkout create cutoff, or null before the first attempt or for legacy rows.</param>
/// <param name="CheckoutLookupOnlyAt">The durable instant recovery became lookup-only, or null while a create remains possible.</param>
/// <param name="CheckoutLeaseToken">The current checkout work lease token, or null when no attempt is unresolved.</param>
/// <param name="CheckoutLeaseUntil">The current checkout work lease expiry, or null for an unresolved lease without expiry.</param>
public sealed record OrderWorkFact(
    Guid OrderId,
    string TenantId,
    Guid SubscriptionId,
    string OfferId,
    int Tier,
    string AddOnCodesCsv,
    string CatalogPriceSnapshot,
    string? VerifiedPriceSnapshot,
    string? SessionId,
    string? ProviderSubscriptionId,
    DateTimeOffset CheckoutRequestedAt,
    int CheckoutCreateAttempts,
    int PaymentStatus,
    DateTimeOffset? PaidThrough,
    int ApprovalStatus,
    bool DesiredEnabled,
    DateTimeOffset? DesiredNotAfter,
    uint DesiredRevision,
    DateTimeOffset? CheckoutExpiresAt,
    string? ProviderInvoiceId,
    DateTimeOffset? PaymentObservedAt,
    long PaymentFenceVersion,
    DateTimeOffset? CheckoutRecoveryWindowStart,
    DateTimeOffset? CheckoutRecoveryWindowEnd,
    string? CheckoutRecoveryCursor,
    string? CheckoutRecoverySessionId,
    string? CheckoutRecoverySubscriptionId,
    DateTimeOffset? LastCheckoutAttemptAt,
    DateTimeOffset? CheckoutCreateForbiddenAt,
    DateTimeOffset? CheckoutCreateDeadline,
    DateTimeOffset? CheckoutLookupOnlyAt,
    Guid? CheckoutLeaseToken,
    DateTimeOffset? CheckoutLeaseUntil);
