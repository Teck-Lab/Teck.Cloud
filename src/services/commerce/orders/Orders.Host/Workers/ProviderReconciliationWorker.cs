using ErrorOr;
using Microsoft.Extensions.Options;
using Teck.Cloud.Commerce.Orders.Application.Orders.Billing;
using Teck.Cloud.Commerce.Orders.Application.Orders.Features.ApplyPaymentSnapshot.V1;
using Teck.Cloud.Commerce.Orders.Application.Orders.Features.CheckoutWork.V1;
using Teck.Cloud.Commerce.Orders.Application.Orders.Responses;
using Teck.Cloud.Commerce.Orders.Application.Orders.Settings;
using Teck.Cloud.Commerce.Orders.Domain.Aggregates.Orders;
using Teck.Cloud.Commerce.Orders.Domain.Common;
using Teck.Cloud.Commerce.Orders.Infrastructure.Work;
using Wolverine;

namespace Teck.Cloud.Commerce.Orders.Host.Workers;

/// <summary>Leased provider work runner; network calls never run inside a database transaction.</summary>
/// <param name="scopeFactory">The scoped service factory.</param>
/// <param name="clock">The application clock.</param>
/// <param name="options">The provider work bounds.</param>
/// <param name="logger">The worker logger.</param>
public sealed partial class ProviderReconciliationWorker(
    IServiceScopeFactory scopeFactory,
    TimeProvider clock,
    IOptions<ProviderWorkOptions> options,
    ILogger<ProviderReconciliationWorker> logger) : BackgroundService
{
    private int RetrySeconds => Math.Max(1, options.Value.RetrySeconds);

    /// <summary>
    /// Gets the create-retention boundary capped at the adapter's fixed
    /// same-key retention. A longer configured value can never keep the worker
    /// on the create path after the adapter has switched to lookup-only
    /// recovery and would drop its persisted discovery checkpoint.
    /// </summary>
    private int AmbiguityHours =>
        Math.Clamp(options.Value.AmbiguityHours, 1, Order.DefaultCheckoutAmbiguityHours);

    /// <inheritdoc/>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = TimeSpan.FromSeconds(Math.Max(1, options.Value.ScanIntervalSeconds));
        using var timer = new PeriodicTimer(interval, clock);
        try
        {
            do
            {
                try
                {
                    await ScanAsync(stoppingToken).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    LogScanFailed(logger, exception);
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException)
        {
            // Host shutdown.
        }
    }

    private static async Task CompleteSessionAsync(
        JobClaim claim,
        IMessageBus bus,
        ProviderReceiptStore receipts,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        _ = await bus.InvokeForTenantAsync<ErrorOr<bool>>(
            claim.TenantId,
            new CompleteReconciliationJobCommand(claim.TenantId, claim.OrderId, claim.JobId, claim.LeaseToken),
            cancellationToken).ConfigureAwait(false);
        await CompleteReceiptAsync(claim, receipts, now, cancellationToken).ConfigureAwait(false);
    }

    private static async Task ApplySessionAsync(
        JobClaim claim,
        IMessageBus bus,
        BillingCheckout checkout,
        string session,
        string? url,
        ProviderReceiptStore receipts,
        DateTimeOffset now,
        CancellationToken cancellationToken,
        bool refreshExisting = false)
    {
        var applied = await bus.InvokeForTenantAsync<ErrorOr<bool>>(
            claim.TenantId,
            new ApplyCheckoutSessionCommand(
                claim.TenantId,
                claim.OrderId,
                claim.JobId,
                claim.LeaseToken,
                session,
                url,
                checkout.ExpiresAt,
                Mode(checkout.Mode),
                checkout.AccountId)
            {
                RefreshExisting = refreshExisting,
            },
            cancellationToken).ConfigureAwait(false);
        if (applied.IsError || !applied.Value)
        {
            return;
        }

        await CompleteReceiptAsync(claim, receipts, now, cancellationToken).ConfigureAwait(false);
    }

    private static async Task CompleteReceiptAsync(
        JobClaim claim,
        ProviderReceiptStore receipts,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (claim.ProviderEventReceiptId is { } receiptId)
        {
            await receipts.MarkCompletedAsync(receiptId, now, cancellationToken).ConfigureAwait(false);
        }
    }

    private static DateTimeOffset FirstAttemptAt(OrderWorkFact facts) =>
        facts.CheckoutRecoveryWindowStart is { } start
            ? start.Add(Order.CheckoutAttemptLookback)
            : facts.LastCheckoutAttemptAt ?? facts.CheckoutRequestedAt;

    private static string TierName(int tier) => tier == (int)Tier.Dedicated ? "dedicated" : "shared";

    private static string Mode(BillingProviderMode mode) => mode == BillingProviderMode.Live ? "live" : "test";

    private static bool IsApplicableSnapshot(BillingReconciliation snapshot) =>
        snapshot.Status is BillingEvidenceStatus.Paid
            or BillingEvidenceStatus.Refunded
            or BillingEvidenceStatus.Disputed
            or BillingEvidenceStatus.Canceled
        || (snapshot.Status == BillingEvidenceStatus.Pending && string.IsNullOrEmpty(snapshot.FailureCode));

    private static string FailureCategory(BillingReconciliation snapshot)
    {
        if (snapshot.Status == BillingEvidenceStatus.Mismatch)
        {
            return "binding_mismatch";
        }

        var failureCode = snapshot.Status == BillingEvidenceStatus.Unavailable ? null : snapshot.FailureCode;
        return failureCode ?? "provider_unavailable";
    }

    private static string RejectionCategory(BillingReconciliation snapshot) =>
        snapshot.Status == BillingEvidenceStatus.Pending && string.IsNullOrEmpty(snapshot.ProviderSessionId)
            ? "provider_unavailable"
            : "binding_mismatch";

    /// <summary>
    /// Gets whether a checkout failure is terminal. An effective-account mismatch
    /// is configuration drift, not conclusive order evidence, so it is
    /// deliberately absent here; correcting the account can resume the same
    /// checkout job and lookup without a new create.
    /// </summary>
    /// <param name="failureCode">The checkout failure code.</param>
    /// <returns>True when the job must stop automatic recovery.</returns>
    private static bool IsTerminalCheckoutFailure(string? failureCode) =>
        string.Equals(failureCode, BillingFailureCodes.InvalidConfiguration, StringComparison.Ordinal)
        || string.Equals(failureCode, BillingFailureCodes.BindingMismatch, StringComparison.Ordinal)
        || string.Equals(failureCode, BillingFailureCodes.CheckoutNotFound, StringComparison.Ordinal);

    private static bool IsApplicableCheckout(BillingCheckout checkout) =>
        checkout.Status is BillingCheckoutStatus.Created or BillingCheckoutStatus.Pending
        || string.Equals(checkout.FailureCode, BillingFailureCodes.CheckoutExpired, StringComparison.Ordinal);

    private static IReadOnlyList<Guid> ObservedReceipts(JobClaim claim, IReadOnlyList<Guid>? receiptIds) =>
        receiptIds ?? (claim.ProviderEventReceiptId is { } receiptId ? [receiptId] : []);

    [LoggerMessage(EventId = 1, Level = LogLevel.Error, Message = "The provider reconciliation scan failed; the next tick retries.")]
    private static partial void LogScanFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 2, Level = LogLevel.Warning, Message = "Provider work failed; the lease expiry retries the work.")]
    private static partial void LogWorkFailed(ILogger logger, Exception exception);

    private static async Task RescheduleAsync(
        IMessageBus bus,
        JobClaim claim,
        string category,
        DateTimeOffset nextDue,
        CancellationToken cancellationToken)
    {
        // Lease-fenced rescheduling only: a busy fence must never fail the
        // receipts that are still waiting on another owner's authoritative apply.
        _ = await bus.InvokeForTenantAsync<ErrorOr<bool>>(
            claim.TenantId,
            new RecordReconciliationFailureCommand(
                claim.TenantId,
                claim.OrderId,
                claim.JobId,
                claim.LeaseToken,
                category,
                nextDue,
                Abandon: false),
            cancellationToken).ConfigureAwait(false);
    }

    private static async Task<(long? Token, OrderWorkFact? Facts)> LoadFencedFactsAsync(
        OrderPaymentFence fence,
        JobClaim claim,
        OrderWorkStore orders,
        CancellationToken cancellationToken)
    {
        var token = await fence.AdvanceAsync(claim.TenantId, claim.OrderId, cancellationToken).ConfigureAwait(false);
        return token is null
            ? (null, null)
            : (token, await orders.LoadAsync(claim.TenantId, claim.OrderId, cancellationToken).ConfigureAwait(false));
    }

    private static BillingOrder BuildOrder(OrderWorkFact facts, IReadOnlyList<BillingVerifiedPriceLine> lines) => new(
        Guid.Parse(facts.TenantId),
        facts.OrderId,
        facts.SubscriptionId,
        facts.OfferId,
        TierName(facts.Tier),
        lines,
        facts.SessionId,
        facts.ProviderSubscriptionId,
        facts.CheckoutRequestedAt,
        facts.ProviderInvoiceId,
        facts.PaidThrough)
    {
        CheckoutRecovery = facts.CheckoutRecoveryWindowStart is { } windowStart &&
                           facts.CheckoutRecoveryWindowEnd is { } windowEnd
            ? new CheckoutRecoveryState(
                windowStart,
                windowEnd,
                facts.CheckoutRecoveryCursor,
                facts.CheckoutRecoverySessionId,
                facts.CheckoutRecoverySubscriptionId)
            : null,
        AttemptedAt = FirstAttemptAt(facts),

        // A cutoff fixed by the durable first attempt is the only create
        // boundary. A legacy row without one cannot prove replay eligibility,
        // so it stays closed instead of inheriting a later configuration.
        CreateDeadline = facts.CheckoutCreateDeadline,
        CreateForbidden = facts.CheckoutCreateForbiddenAt is not null
            || facts.CheckoutLookupOnlyAt is not null
            || (facts.CheckoutCreateAttempts > 0 && facts.CheckoutCreateDeadline is null),
    };

    private async Task ScanAsync(CancellationToken cancellationToken)
    {
        var scope = scopeFactory.CreateAsyncScope();
        try
        {
            var provider = scope.ServiceProvider;
            var now = clock.GetUtcNow();
            var token = Guid.NewGuid();
            var leaseUntil = now.AddSeconds(Math.Max(1, options.Value.LeaseSeconds));
            var claims = await provider.GetRequiredService<ReconciliationJobStore>()
                .ClaimAsync(now, token, leaseUntil, Math.Clamp(options.Value.BatchSize, 1, 20), cancellationToken)
                .ConfigureAwait(false);
            var bus = provider.GetRequiredService<IMessageBus>();
            var billing = provider.GetRequiredService<ICommerceBilling>();
            var orders = provider.GetRequiredService<OrderWorkStore>();
            var receipts = provider.GetRequiredService<ProviderReceiptStore>();
            foreach (var claim in claims)
            {
                try
                {
                    await ProcessAsync(claim, bus, billing, orders, receipts, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    LogWorkFailed(logger, exception);
                }
            }
        }
        finally
        {
            await scope.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task ProcessAsync(
        JobClaim claim,
        IMessageBus bus,
        ICommerceBilling billing,
        OrderWorkStore orders,
        ProviderReceiptStore receipts,
        CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var facts = await orders.LoadAsync(claim.TenantId, claim.OrderId, cancellationToken).ConfigureAwait(false);
        if (facts is null)
        {
            await FailAsync(bus, claim, "order_not_found", now.AddHours(1), abandon: true, receipts, cancellationToken).ConfigureAwait(false);
            return;
        }

        switch (claim.Kind)
        {
            case ReconciliationKind.CheckoutSession:
                await ProcessCheckoutAsync(claim, facts, bus, billing, orders, receipts, now, cancellationToken).ConfigureAwait(false);
                break;
            case ReconciliationKind.PaymentVerification:
            case ReconciliationKind.PaymentRenewalCheck:
                await ProcessPaymentAsync(claim, bus, billing, orders, receipts, now, cancellationToken).ConfigureAwait(false);
                break;
            default:
                await FailAsync(bus, claim, "unsupported_work", now.AddHours(1), abandon: true, receipts, cancellationToken).ConfigureAwait(false);
                break;
        }
    }

    private async Task ProcessCheckoutAsync(
        JobClaim claim,
        OrderWorkFact facts,
        IMessageBus bus,
        ICommerceBilling billing,
        OrderWorkStore orders,
        ProviderReceiptStore receipts,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (facts.SessionId is not null)
        {
            if (facts.CheckoutExpiresAt is null)
            {
                await RefreshCheckoutAsync(claim, facts, bus, billing, receipts, now, cancellationToken)
                    .ConfigureAwait(false);
                return;
            }

            await CompleteSessionAsync(claim, bus, receipts, now, cancellationToken).ConfigureAwait(false);
            return;
        }

        var checkoutLeaseExpired = facts.CheckoutLeaseToken is not null
            && (facts.CheckoutLeaseUntil is null || facts.CheckoutLeaseUntil <= now);
        var recoveryEvidence = facts.CheckoutRecoveryCursor is not null
            || facts.CheckoutRecoverySessionId is not null
            || facts.CheckoutRecoverySubscriptionId is not null;

        // A predecessor row without a durable cutoff cannot establish replay
        // eligibility: an unknown historical cutoff means create stays closed
        // and only lookup may resolve the attempt.
        var cutoffUnknown = facts.CheckoutCreateDeadline is null;
        var cutoffExpired = facts.CheckoutCreateDeadline is { } deadline && now > deadline;
        if (facts.CheckoutCreateAttempts > 0
            && (facts.CheckoutCreateForbiddenAt is not null
                || facts.CheckoutLookupOnlyAt is not null
                || recoveryEvidence
                || checkoutLeaseExpired
                || cutoffUnknown
                || cutoffExpired))
        {
            await RecoverCheckoutAsync(claim, facts, bus, billing, orders, receipts, now, cancellationToken).ConfigureAwait(false);
            return;
        }

        var verification = await VerifyPriceAsync(claim, facts, bus, billing, receipts, now, cancellationToken)
            .ConfigureAwait(false);
        if (verification is null)
        {
            return;
        }

        await StartCheckoutAsync(claim, facts, bus, billing, receipts, verification, now, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task RecoverCheckoutAsync(
        JobClaim claim,
        OrderWorkFact facts,
        IMessageBus bus,
        ICommerceBilling billing,
        OrderWorkStore orders,
        ProviderReceiptStore receipts,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        // After the idempotency retention window a new create is forbidden:
        // recover the provider objects by the stored metadata only.
        var lines = PriceSnapshot.Decode(facts.VerifiedPriceSnapshot);
        if (lines.Count == 0)
        {
            await FailAsync(bus, claim, "invalid_configuration", now.AddHours(1), abandon: true, receipts, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (!await BeginRecoveryAsync(claim, bus, lines, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        // Re-read after beginning the attempt so the scan starts from the fixed
        // window and persisted cursor/candidate instead of the pre-lease snapshot.
        var current = await orders.LoadAsync(claim.TenantId, claim.OrderId, cancellationToken).ConfigureAwait(false);
        if (current is null)
        {
            await FailAsync(bus, claim, "order_not_found", now.AddHours(1), abandon: true, receipts, cancellationToken).ConfigureAwait(false);
            return;
        }

        BillingCheckout checkout;
        try
        {
            checkout = await billing.RecoverAsync(BuildOrder(current, lines), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _ = exception;
            await FailAsync(bus, claim, "provider_unavailable", now.AddSeconds(RetrySeconds), abandon: false, receipts, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (checkout.ProviderSessionId is { } session && IsApplicableCheckout(checkout))
        {
            // An open session recovers its URL. A completed or expired session
            // is bound without a payable URL so the durable verification job can
            // settle it; a verified expiry must not retry lookup forever.
            await ApplySessionAsync(claim, bus, checkout, session, checkout.CheckoutUrl, receipts, now, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        // Lookup-only recovery has no create ambiguity left to time out. An
        // inconclusive scan carries its cursor and candidate forward and retries;
        // only a conclusive absence, invalid configuration or a binding conflict
        // may stop automatic recovery.
        await FailAsync(
            bus,
            claim,
            checkout.FailureCode ?? "checkout_ambiguous",
            now.AddSeconds(RetrySeconds),
            abandon: IsTerminalCheckoutFailure(checkout.FailureCode),
            receipts,
            cancellationToken,
            recovery: checkout.Recovery).ConfigureAwait(false);
    }

    private async Task<bool> BeginRecoveryAsync(
        JobClaim claim,
        IMessageBus bus,
        IReadOnlyList<BillingVerifiedPriceLine> lines,
        CancellationToken cancellationToken)
    {
        var began = await bus.InvokeForTenantAsync<ErrorOr<bool>>(
            claim.TenantId,
            new BeginCheckoutAttemptCommand(
                claim.TenantId,
                claim.OrderId,
                claim.JobId,
                claim.LeaseToken,
                lines)
            {
                Recovery = true,
                AmbiguityHours = this.AmbiguityHours,
            },
            cancellationToken).ConfigureAwait(false);
        return !began.IsError && began.Value;
    }

    private async Task RefreshCheckoutAsync(
        JobClaim claim,
        OrderWorkFact facts,
        IMessageBus bus,
        ICommerceBilling billing,
        ProviderReceiptStore receipts,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        // A legacy binding without expiry is enriched in place: only the stored
        // session may be looked up, and no create path is ever reachable here.
        var lines = PriceSnapshot.Decode(facts.VerifiedPriceSnapshot);
        if (lines.Count == 0)
        {
            await FailAsync(bus, claim, "invalid_configuration", now.AddHours(1), abandon: true, receipts, cancellationToken).ConfigureAwait(false);
            return;
        }

        BillingCheckout checkout;
        try
        {
            checkout = await billing.RecoverAsync(BuildOrder(facts, lines), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _ = exception;
            await FailAsync(bus, claim, "provider_unavailable", now.AddSeconds(RetrySeconds), abandon: false, receipts, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (checkout.ProviderSessionId is { } session
            && string.Equals(session, facts.SessionId, StringComparison.Ordinal)
            && IsApplicableCheckout(checkout))
        {
            // The provider answered for the already-bound session. Its URL and
            // expiry are authoritative even when the session is no longer usable:
            // an empty refresh clears a stale payable URL instead of retaining it.
            // A binding mismatch is never applied as a refresh; it must abandon.
            await ApplySessionAsync(
                claim,
                bus,
                checkout,
                session,
                checkout.CheckoutUrl,
                receipts,
                now,
                cancellationToken,
                refreshExisting: true).ConfigureAwait(false);
            return;
        }

        await FailAsync(
            bus,
            claim,
            checkout.FailureCode ?? "checkout_unavailable",
            now.AddSeconds(RetrySeconds),
            abandon: IsTerminalCheckoutFailure(checkout.FailureCode),
            receipts,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<BillingPriceVerification?> VerifyPriceAsync(
        JobClaim claim,
        OrderWorkFact facts,
        IMessageBus bus,
        ICommerceBilling billing,
        ProviderReceiptStore receipts,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var catalog = PriceSnapshot.DecodeCatalog(facts.CatalogPriceSnapshot);
        if (catalog is null)
        {
            await FailAsync(bus, claim, "invalid_configuration", now.AddSeconds(RetrySeconds), abandon: false, receipts, cancellationToken).ConfigureAwait(false);
            return null;
        }

        BillingPriceVerification verification;
        try
        {
            verification = await billing.ValidatePriceAsync(catalog, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _ = exception;
            await FailAsync(bus, claim, "provider_unavailable", now.AddSeconds(RetrySeconds), abandon: false, receipts, cancellationToken).ConfigureAwait(false);
            return null;
        }

        if (verification.Status == BillingPriceVerificationStatus.Verified)
        {
            return verification;
        }

        await FailAsync(
            bus,
            claim,
            verification.FailureCode ?? "provider_unavailable",
            now.AddSeconds(RetrySeconds),
            abandon: false,
            receipts,
            cancellationToken).ConfigureAwait(false);
        return null;
    }

    private async Task StartCheckoutAsync(
        JobClaim claim,
        OrderWorkFact facts,
        IMessageBus bus,
        ICommerceBilling billing,
        ProviderReceiptStore receipts,
        BillingPriceVerification verification,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var remaining = claim.LeaseUntil - clock.GetUtcNow();
        if (remaining <= TimeSpan.Zero)
        {
            // The claim lease already expired; do not start provider work whose
            // outcome can no longer be durably recorded.
            return;
        }

        // A create that outlives the claim lease must not run on: its outcome
        // could no longer be persisted, and a replay could issue a second POST.
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        attempt.CancelAfter(remaining);

        var firstAttempt = facts.CheckoutCreateAttempts == 0;
        if (!await BeginCheckoutAsync(claim, bus, verification.Lines, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        // The durable cutoff fixed by the first attempt wins for every later
        // claim; a restart with a longer setting cannot extend it.
        var firstAttemptAt = firstAttempt ? now : FirstAttemptAt(facts);
        var createDeadline = EffectiveCreateDeadline(firstAttempt, now, facts);
        var withinRetention = firstAttempt || now <= createDeadline;
        var order = BuildOrder(facts, verification.Lines) with
        {
            AttemptedAt = firstAttemptAt,
            CreateDeadline = createDeadline,

            // The claim lease is the absolute send deadline: a send started at
            // or after it could outlive the durable attempt fence.
            DispatchDeadline = claim.LeaseUntil,
        };
        BillingCheckout checkout;
        try
        {
            checkout = withinRetention
                ? await billing.CreateAsync(order, attempt.Token).ConfigureAwait(false)
                : await billing.RecoverAsync(order, attempt.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // The lease deadline won while the provider call was in flight. Leave
            // the order's durable checkout lease in place: its expiry is the
            // signal that forces the next claim to resolve the send by lookup.
            return;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _ = exception;
            await FailAsync(bus, claim, "provider_unavailable", now.AddSeconds(RetrySeconds), abandon: false, receipts, cancellationToken).ConfigureAwait(false);
            return;
        }

        await HandleCheckoutOutcomeAsync(claim, bus, checkout, receipts, now, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task HandleCheckoutOutcomeAsync(
        JobClaim claim,
        IMessageBus bus,
        BillingCheckout checkout,
        ProviderReceiptStore receipts,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (string.Equals(checkout.FailureCode, BillingFailureCodes.CreateNotDispatched, StringComparison.Ordinal))
        {
            // The create was canceled before its POST was dispatched: no
            // provider request can have escaped. Record the distinction so the
            // expired order lease is released for a later create instead of
            // being mistaken for an ambiguous send that forces lookup-only.
            // This known outcome must persist through host shutdown, so its
            // cleanup is bounded and independent of the worker stopping token.
            // A failed cleanup leaves the expired order lease as the
            // conservative next-claim signal.
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try
            {
                await FailAsync(
                    bus,
                    claim,
                    BillingFailureCodes.CreateNotDispatched,
                    now.AddSeconds(RetrySeconds),
                    abandon: false,
                    receipts,
                    cleanup.Token,
                    undispatched: true).ConfigureAwait(false);
            }
            catch (OperationCanceledException exception)
            {
                LogWorkFailed(logger, exception);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                LogWorkFailed(logger, exception);
            }

            return;
        }

        if (checkout.ProviderSessionId is { } session && IsApplicableCheckout(checkout))
        {
            await ApplySessionAsync(claim, bus, checkout, session, checkout.CheckoutUrl, receipts, now, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        await FailCheckoutAsync(claim, bus, checkout, receipts, now, cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> BeginCheckoutAsync(
        JobClaim claim,
        IMessageBus bus,
        IReadOnlyList<BillingVerifiedPriceLine> lines,
        CancellationToken cancellationToken)
    {
        var began = await bus.InvokeForTenantAsync<ErrorOr<bool>>(
            claim.TenantId,
            new BeginCheckoutAttemptCommand(
                claim.TenantId,
                claim.OrderId,
                claim.JobId,
                claim.LeaseToken,
                lines)
            {
                AmbiguityHours = this.AmbiguityHours,
            },
            cancellationToken).ConfigureAwait(false);
        return !began.IsError && began.Value;
    }

    private DateTimeOffset EffectiveCreateDeadline(bool firstAttempt, DateTimeOffset now, OrderWorkFact facts) =>
        firstAttempt
            ? now.AddHours(AmbiguityHours)

            // A later attempt with no durable cutoff cannot prove replay
            // eligibility, so the closed bound forces lookup-only recovery.
            : facts.CheckoutCreateDeadline ?? DateTimeOffset.MinValue;

    private Task FailCheckoutAsync(
        JobClaim claim,
        IMessageBus bus,
        BillingCheckout checkout,
        ProviderReceiptStore receipts,
        DateTimeOffset now,
        CancellationToken cancellationToken) =>
        FailAsync(
            bus,
            claim,
            checkout.FailureCode ?? "checkout_unavailable",
            now.AddSeconds(RetrySeconds),
            abandon: false,
            receipts,
            cancellationToken,
            recovery: checkout.Recovery,
            forbidCheckoutCreate: checkout.ReplayForbidden);

    private async Task ProcessPaymentAsync(
        JobClaim claim,
        IMessageBus bus,
        ICommerceBilling billing,
        OrderWorkStore orders,
        ProviderReceiptStore receipts,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var remaining = claim.LeaseUntil - clock.GetUtcNow();
        if (remaining <= TimeSpan.Zero)
        {
            // The lease already expired; do not touch receipts or provider state.
            // The next claim can retry after the database lease is reclaimed.
            return;
        }

        attempt.CancelAfter(remaining);
        IReadOnlyList<Guid> receiptIds;
        (bool Busy, bool Missing, BillingReconciliation? Snapshot, bool Applied) claimOutcome;
        try
        {
            // Snapshot the bounded outstanding receipts inside the lease deadline;
            // a slow receipt query must not escape the worker cancellation boundary.
            receiptIds = claim.Kind == ReconciliationKind.PaymentVerification
                ? await receipts.ListOutstandingAsync(claim.TenantId, claim.OrderId, attempt.Token).ConfigureAwait(false)
                : [];
            claimOutcome = await ReconcilePaymentAsync(
                claim,
                bus,
                billing,
                orders,
                receiptIds,
                now,
                attempt.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // The lease deadline won. Leave the job and its receipts untouched;
            // the claim expires and a later worker owns a fresh attempt.
            return;
        }

        await HandlePaymentOutcomeAsync(
            claim,
            bus,
            receipts,
            receiptIds,
            now,
            claimOutcome,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task HandlePaymentOutcomeAsync(
        JobClaim claim,
        IMessageBus bus,
        ProviderReceiptStore receipts,
        IReadOnlyList<Guid> receiptIds,
        DateTimeOffset now,
        (bool Busy, bool Missing, BillingReconciliation? Snapshot, bool Applied) outcome,
        CancellationToken cancellationToken)
    {
        if (outcome.Busy)
        {
            return;
        }

        if (outcome.Missing)
        {
            await FailAsync(bus, claim, "order_not_found", now.AddHours(1), abandon: true, receipts, cancellationToken, receiptIds).ConfigureAwait(false);
            return;
        }

        if (outcome.Snapshot is null)
        {
            await FailAsync(bus, claim, "provider_unavailable", now.AddSeconds(RetrySeconds), abandon: false, receipts, cancellationToken, receiptIds).ConfigureAwait(false);
            return;
        }

        if (!IsApplicableSnapshot(outcome.Snapshot))
        {
            await FailAsync(bus, claim, FailureCategory(outcome.Snapshot), now.AddSeconds(RetrySeconds), abandon: false, receipts, cancellationToken, receiptIds).ConfigureAwait(false);
            return;
        }

        if (!outcome.Applied)
        {
            // The handler rejected on a lost lease or a binding mismatch and made no
            // receipt or payment mutation. Recording the failure is itself lease
            // fenced, so an expired owner leaves the work to its next claim.
            await FailAsync(bus, claim, RejectionCategory(outcome.Snapshot), now.AddSeconds(RetrySeconds), abandon: false, receipts, cancellationToken, receiptIds).ConfigureAwait(false);
        }
    }

    private async Task<(bool Busy, bool Missing, BillingReconciliation? Snapshot, bool Applied)> ReconcilePaymentAsync(
        JobClaim claim,
        IMessageBus bus,
        ICommerceBilling billing,
        OrderWorkStore orders,
        IReadOnlyList<Guid> receiptIds,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        // One order-scoped fence spans the provider read and the authoritative
        // commit, so verification and renewal jobs cannot interleave observations.
        // The fence is its own session-level connection, outside any transaction.
        var fence = await orders.TryAcquirePaymentFenceAsync(
            claim.TenantId,
            claim.OrderId,
            cancellationToken).ConfigureAwait(false);
        await using var fenceLifetime = fence.ConfigureAwait(false);
        if (!fence.IsHeld)
        {
            // Another owner is mid-flight. Rescheduling without touching the
            // receipts keeps them actionable for the eventual authoritative apply.
            await RescheduleAsync(bus, claim, "payment_fence_busy", now.AddSeconds(RetrySeconds), cancellationToken).ConfigureAwait(false);
            return (Busy: true, Missing: false, Snapshot: null, Applied: false);
        }

        var (token, facts) = await LoadFencedFactsAsync(fence, claim, orders, cancellationToken).ConfigureAwait(false);
        if (token is null || facts is null)
        {
            return (Busy: false, Missing: true, Snapshot: null, Applied: false);
        }

        if (facts.PaymentFenceVersion != token.Value)
        {
            // A successor advanced the fence before our facts read; do not let
            // this stale attempt call the provider or apply its result.
            await RescheduleAsync(bus, claim, "payment_fence_superseded", now.AddSeconds(RetrySeconds), cancellationToken).ConfigureAwait(false);
            return (Busy: true, Missing: false, Snapshot: null, Applied: false);
        }

        var order = BuildOrder(facts, PriceSnapshot.Decode(facts.VerifiedPriceSnapshot));
        BillingReconciliation? snapshot;
        try
        {
            snapshot = await billing.ReconcileAsync(order, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _ = exception;
            snapshot = null;
        }

        if (snapshot is null || !IsApplicableSnapshot(snapshot))
        {
            return (Busy: false, Missing: false, snapshot, Applied: false);
        }

        var result = await bus.InvokeForTenantAsync<ErrorOr<bool>>(
            claim.TenantId,
            new ApplyPaymentSnapshotCommand(claim.TenantId, claim.OrderId, claim.JobId, claim.LeaseToken, snapshot)
            {
                ReceiptIds = receiptIds,
                RetrySeconds = RetrySeconds,
                RequirePaymentFence = true,
                ExpectedPaymentObservedAt = facts.PaymentObservedAt,
                ExpectedPaymentFenceVersion = facts.PaymentFenceVersion,
            },
            cancellationToken).ConfigureAwait(false);
        return (Busy: false, Missing: false, snapshot, Applied: !result.IsError && result.Value);
    }

    private async Task FailAsync(
        IMessageBus bus,
        JobClaim claim,
        string category,
        DateTimeOffset nextDue,
        bool abandon,
        ProviderReceiptStore receipts,
        CancellationToken cancellationToken,
        IReadOnlyList<Guid>? receiptIds = null,
        CheckoutRecoveryState? recovery = null,
        bool forbidCheckoutCreate = false,
        bool undispatched = false)
    {
        var recorded = await bus.InvokeForTenantAsync<ErrorOr<bool>>(
            claim.TenantId,
            new RecordReconciliationFailureCommand(
                claim.TenantId,
                claim.OrderId,
                claim.JobId,
                claim.LeaseToken,
                category,
                nextDue,
                abandon)
            {
                Recovery = recovery,
                ForbidCheckoutCreate = forbidCheckoutCreate,
                Undispatched = undispatched,
            },
            cancellationToken).ConfigureAwait(false);
        if (recorded.IsError || !recorded.Value)
        {
            return;
        }

        // Only the receipts observed for this attempt are marked; completed receipts
        // are never downgraded and unseen ids are never touched.
        foreach (var receiptId in ObservedReceipts(claim, receiptIds))
        {
            await receipts.MarkFailedAsync(receiptId, category, clock.GetUtcNow(), cancellationToken).ConfigureAwait(false);
        }
    }
}
