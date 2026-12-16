using ErrorOr;
using Microsoft.EntityFrameworkCore;
using SharedKernel.Core.Database;
using Teck.Cloud.Commerce.Orders.Application.Orders.Billing;
using Teck.Cloud.Commerce.Orders.Domain.Aggregates.Orders;
using Teck.Cloud.Commerce.Orders.Domain.Aggregates.Reconciliation;
using Teck.Cloud.Commerce.Orders.Domain.Common;

namespace Teck.Cloud.Commerce.Orders.Application.Orders.Features.CheckoutWork.V1;

/// <summary>Checkout work handlers.</summary>
public static class CheckoutWorkHandler
{
    /// <summary>Persists the immutable verified price snapshot and starts the attempt.</summary>
    /// <param name="command">The command.</param>
    /// <param name="orders">The tracked order repository.</param>
    /// <param name="jobs">The tracked job repository.</param>
    /// <param name="unitOfWork">The save boundary.</param>
    /// <param name="clock">The application clock.</param>
    /// <param name="cancellationToken">Operation cancellation.</param>
    /// <returns>True when the attempt started.</returns>
    public static Task<ErrorOr<bool>> HandleAsync(
        BeginCheckoutAttemptCommand command,
        IGenericWriteRepository<Order, Guid> orders,
        IGenericWriteRepository<ReconciliationJob, Guid> jobs,
        IUnitOfWork unitOfWork,
        TimeProvider clock,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        return BeginAttemptAsync(command, orders, jobs, unitOfWork, clock, cancellationToken);
    }

    /// <summary>Binds the session and completes the checkout job.</summary>
    /// <param name="command">The command.</param>
    /// <param name="orders">The tracked order repository.</param>
    /// <param name="jobs">The tracked job repository.</param>
    /// <param name="unitOfWork">The save boundary.</param>
    /// <param name="clock">The application clock.</param>
    /// <param name="cancellationToken">Operation cancellation.</param>
    /// <returns>True when applied.</returns>
    public static Task<ErrorOr<bool>> HandleAsync(
        ApplyCheckoutSessionCommand command,
        IGenericWriteRepository<Order, Guid> orders,
        IGenericWriteRepository<ReconciliationJob, Guid> jobs,
        IUnitOfWork unitOfWork,
        TimeProvider clock,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        return BindSessionAsync(command, orders, jobs, unitOfWork, clock, cancellationToken);
    }

    /// <summary>Records the sanitized failure and releases the order lease.</summary>
    /// <param name="command">The command.</param>
    /// <param name="orders">The tracked order repository.</param>
    /// <param name="jobs">The tracked job repository.</param>
    /// <param name="unitOfWork">The save boundary.</param>
    /// <param name="clock">The application clock.</param>
    /// <param name="cancellationToken">Operation cancellation.</param>
    /// <returns>True when applied.</returns>
    public static Task<ErrorOr<bool>> HandleAsync(
        RecordReconciliationFailureCommand command,
        IGenericWriteRepository<Order, Guid> orders,
        IGenericWriteRepository<ReconciliationJob, Guid> jobs,
        IUnitOfWork unitOfWork,
        TimeProvider clock,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        return RecordFailureAsync(command, orders, jobs, unitOfWork, clock, cancellationToken);
    }

    private static async Task<ErrorOr<bool>> BeginAttemptAsync(
        BeginCheckoutAttemptCommand command,
        IGenericWriteRepository<Order, Guid> orders,
        IGenericWriteRepository<ReconciliationJob, Guid> jobs,
        IUnitOfWork unitOfWork,
        TimeProvider clock,
        CancellationToken cancellationToken)
    {
        var job = await jobs.LoadForUpdateAsync(command.JobId, cancellationToken).ConfigureAwait(false);
        if (job is null)
        {
            return false;
        }

        var order = await orders.LoadForUpdateAsync(command.OrderId, cancellationToken).ConfigureAwait(false);
        if (order is null)
        {
            return false;
        }

        // Read the clock after the tracked rows are loaded so the fixed recovery
        // window and the lease check use one instant at the write boundary.
        var now = clock.GetUtcNow();
        if (!job.HasLiveLease(command.LeaseToken, now) || job.OrderId != command.OrderId
            || !string.Equals(job.TenantId, command.TenantId, StringComparison.Ordinal)
            || job.Kind != ReconciliationKind.CheckoutSession || job.Status != ReconciliationStatus.Pending)
        {
            return false;
        }

        if (command.Recovery ? !order.CanRecoverCheckoutAt(now) : !order.CanCheckoutAt(now))
        {
            return false;
        }

        if (!command.Recovery && !order.TrySetVerifiedPriceSnapshot(PriceSnapshot.Encode(command.Lines)))
        {
            return false;
        }

        if (command.Recovery)
        {
            // Fix the provider lookup window once so restarted scans resume the
            // exact bound; an already-fixed window is never moved.
            if (!order.TryBeginCheckoutRecovery(now))
            {
                return false;
            }
        }
        else
        {
            order.BeginCheckoutAttempt(now, command.AmbiguityHours);
        }

        if (!order.TryBeginCheckoutLease(command.LeaseToken, job.LeaseUntil ?? now.AddSeconds(60), now))
        {
            return false;
        }

        _ = await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    private static async Task<ErrorOr<bool>> BindSessionAsync(
        ApplyCheckoutSessionCommand command,
        IGenericWriteRepository<Order, Guid> orders,
        IGenericWriteRepository<ReconciliationJob, Guid> jobs,
        IUnitOfWork unitOfWork,
        TimeProvider clock,
        CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var job = await jobs.LoadForUpdateAsync(command.JobId, cancellationToken).ConfigureAwait(false);
        if (job is null)
        {
            return false;
        }

        if (!job.HasLiveLease(command.LeaseToken, now) || job.OrderId != command.OrderId
            || !string.Equals(job.TenantId, command.TenantId, StringComparison.Ordinal)
            || job.Kind != ReconciliationKind.CheckoutSession)
        {
            return false;
        }

        var order = await orders.LoadForUpdateAsync(command.OrderId, cancellationToken).ConfigureAwait(false);
        if (order is null)
        {
            return false;
        }

        if (command.RefreshExisting)
        {
            return await RefreshBindingAsync(
                command,
                order,
                job,
                unitOfWork,
                now,
                cancellationToken).ConfigureAwait(false);
        }

        var wasBound = order.CheckoutProviderSessionId is not null;
        var bound = order.ApplyCheckoutSession(
            command.LeaseToken,
            command.SessionId,
            command.CheckoutUrl,
            command.ExpiresAt,
            command.Mode,
            command.AccountId,
            now);
        if (bound.IsError)
        {
            return false;
        }

        // A missing webhook must not strand a paid checkout: the first binding
        // starts authoritative payment verification in the same save. An
        // idempotent rebind, or a webhook that already parked verification,
        // must never create a duplicate job.
        if (!wasBound)
        {
            await EnsureInitialVerificationAsync(command, jobs, now, cancellationToken).ConfigureAwait(false);
        }

        job.Complete(now);
        _ = await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    private static async Task<ErrorOr<bool>> RefreshBindingAsync(
        ApplyCheckoutSessionCommand command,
        Order order,
        ReconciliationJob job,
        IUnitOfWork unitOfWork,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        // A refresh only enriches an existing binding under the claimed job
        // lease; it never takes or needs a checkout create lease.
        var refreshed = order.RefreshCheckoutSession(
            command.SessionId,
            command.CheckoutUrl,
            command.ExpiresAt,
            command.Mode,
            command.AccountId,
            now);
        if (refreshed.IsError)
        {
            return false;
        }

        job.Complete(now);
        _ = await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    private static async Task EnsureInitialVerificationAsync(
        ApplyCheckoutSessionCommand command,
        IGenericWriteRepository<ReconciliationJob, Guid> jobs,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var pendingVerification = await jobs.FindOneAsync(
            candidate => candidate.TenantId == command.TenantId
                && candidate.OrderId == command.OrderId
                && candidate.Kind == ReconciliationKind.PaymentVerification
                && candidate.Status == ReconciliationStatus.Pending,
            cancellationToken).ConfigureAwait(false);
        if (pendingVerification is null)
        {
            await jobs.AddAsync(
                ReconciliationJob.Create(
                    command.TenantId,
                    command.OrderId,
                    ReconciliationKind.PaymentVerification,
                    now,
                    now),
                cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task<ErrorOr<bool>> RecordFailureAsync(
        RecordReconciliationFailureCommand command,
        IGenericWriteRepository<Order, Guid> orders,
        IGenericWriteRepository<ReconciliationJob, Guid> jobs,
        IUnitOfWork unitOfWork,
        TimeProvider clock,
        CancellationToken cancellationToken)
    {
        var job = await jobs.LoadForUpdateAsync(command.JobId, cancellationToken).ConfigureAwait(false);
        if (job is null)
        {
            return false;
        }

        var order = await orders.LoadForUpdateAsync(command.OrderId, cancellationToken).ConfigureAwait(false);

        // Read the clock after both tracked rows are loaded so an expired lease
        // cannot be accepted at the persistence boundary.
        var now = clock.GetUtcNow();
        if (!job.HasLiveLease(command.LeaseToken, now) || job.OrderId != command.OrderId
            || !string.Equals(job.TenantId, command.TenantId, StringComparison.Ordinal))
        {
            await ReleaseUndispatchedCheckoutLeaseAsync(command, order, job, unitOfWork, now, cancellationToken)
                .ConfigureAwait(false);
            return false;
        }

        if (order is not null && job.Kind == ReconciliationKind.CheckoutSession)
        {
            if (command.Recovery is { } recovery)
            {
                // Persist the fixed window, provider cursor and verified candidate
                // under the same live lease that performed the provider read.
                _ = order.RecordCheckoutRecovery(
                    command.LeaseToken,
                    recovery.WindowStart,
                    recovery.WindowEnd,
                    recovery.Cursor,
                    recovery.CandidateSessionId,
                    recovery.CandidateSubscriptionId,
                    now);
            }

            if (command.ForbidCheckoutCreate)
            {
                // An explicit provider veto is durable: later claims on this
                // order may only look the create up, never replay it.
                order.ForbidCheckoutCreateReplay(now);
            }

            order.ReleaseCheckoutLease(command.LeaseToken, command.Category, now);
        }

        if (command.Abandon)
        {
            job.Abandon(command.Category, now);
        }
        else
        {
            job.RecordFailure(command.NextDueAt, command.Category, now);
        }

        _ = await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    private static async Task ReleaseUndispatchedCheckoutLeaseAsync(
        RecordReconciliationFailureCommand command,
        Order? order,
        ReconciliationJob job,
        IUnitOfWork unitOfWork,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (!command.Undispatched
            || job.Kind != ReconciliationKind.CheckoutSession
            || job.OrderId != command.OrderId
            || !string.Equals(job.TenantId, command.TenantId, StringComparison.Ordinal)
            || order is null)
        {
            return;
        }

        // A create canceled before dispatch leaves an expired checkout lease
        // whose token is the fence for this order: only the claim that began
        // the attempt may clear it. The token is a database concurrency
        // condition, so a successor's lease is never overwritten here; the
        // successor owns it and this stale cleanup no-ops. The expired job and
        // its receipts stay untouched; its next claim resolves the interrupted
        // attempt.
        try
        {
            order.ReleaseCheckoutLease(command.LeaseToken, command.Category, now);
            _ = await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateConcurrencyException)
        {
            // The successor's checkout lease won the fence; this attempt must
            // not release or record anything against the order. Refresh the
            // tracked row so the pending update is reset: the transactional
            // host handler saves again after this method returns, and a stale
            // replayed UPDATE would fault that save instead of no-oping.
            if (unitOfWork is DbContext context)
            {
                await context.Entry(order).ReloadAsync(cancellationToken).ConfigureAwait(false);
            }
        }
    }
}
