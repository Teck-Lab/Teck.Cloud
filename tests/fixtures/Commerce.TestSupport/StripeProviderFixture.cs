using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Commerce.TestSupport;

/// <summary>Signed Stripe-shaped HTTP provider used by the real Stripe.NET adapter.</summary>
public sealed class StripeProviderFixture : IAsyncLifetime
{
    /// <summary>The configured shared monthly price identifier.</summary>
    public const string SharedPriceId = "price_shared_fixture";

    /// <summary>The configured dedicated monthly price identifier.</summary>
    public const string DedicatedPriceId = "price_dedicated_fixture";

    /// <summary>A different price identifier carrying the same fixture total as the shared price.</summary>
    public const string SameTotalAlternatePriceId = "price_same_total_fixture";

    /// <summary>The configured replica add-on price identifier.</summary>
    public const string ReplicaPriceId = "price_replica_fixture";

    /// <summary>The configured provider account identifier.</summary>
    public const string AccountId = "acct_commerce_fixture";

    private static readonly OrderControls DefaultControls = new(
        PaymentIntentBacked: false,
        HeaderStart: null,
        HeaderEnd: null,
        LineStart: null,
        LineEnd: null,
        RenewalInvoiceId: null,
        SessionExpiresAt: null,
        SessionCreatedAt: null,
        OmitInvoicePayments: false,
        SplitInvoicePayments: false,
        HideSubscriptionSearch: false,
        InvoicePaymentAmountMinor: null);

    private readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web);
    private readonly Dictionary<string, ProviderState> _byOrder = [with(StringComparer.Ordinal)];
    private readonly Dictionary<string, ProviderState> _bySession = [with(StringComparer.Ordinal)];
    private readonly Dictionary<string, ProviderState> _bySubscription = [with(StringComparer.Ordinal)];
    private readonly Dictionary<string, ProviderState> _byInvoice = [with(StringComparer.Ordinal)];
    private readonly Dictionary<string, string> _idempotentSessions = [with(StringComparer.Ordinal)];
    private readonly Dictionary<string, OrderControls> _controls = [with(StringComparer.Ordinal)];
    private readonly Dictionary<string, RenewalInvoice> _renewalInvoices = [with(StringComparer.Ordinal)];
    private readonly List<SeededSession> _seededSessions = [];
    private readonly HashSet<string> _stalledSessionScanCursors = [with(StringComparer.Ordinal)];
    private readonly Dictionary<string, int> _stalledSessionScanServes = [with(StringComparer.Ordinal)];
    private readonly List<string> _sessionScanStartingAfterRequests = [];
    private readonly List<string> _filteredSessionScanStartingAfterRequests = [];
    private readonly List<string> _subscriptionSearchPages = [];
    private readonly List<SeededSubscription> _seededSubscriptions = [];
    private readonly Dictionary<string, List<Dictionary<string, string>>> _createForms = [with(StringComparer.Ordinal)];
    private readonly Dictionary<string, List<string>> _sessionCreateIdempotencyKeys = [with(StringComparer.Ordinal)];
    private readonly Dictionary<string, SessionCreateFailure> _sessionCreateFailures = [with(StringComparer.Ordinal)];
    private readonly Dictionary<string, int> _paymentIntentReads = [with(StringComparer.Ordinal)];
    private readonly Lock _sync = new();
    private readonly DateTimeOffset _sessionExpiresAt = DateTimeOffset.UtcNow.AddHours(24);
    private WebApplication? _app;

    private string _effectiveAccountId = AccountId;
    private TaskCompletionSource _accountPauseCanceled = NewPauseSignal();
    private TaskCompletionSource _accountPauseEntered = NewPauseSignal();
    private TaskCompletionSource _sessionCreatePauseCanceled = NewPauseSignal();
    private bool _accountPauseArmed;
    private bool _sessionCreatePauseArmed;
    private int _accountPauseSkipRemaining;

    /// <summary>Gets the provider API base URL.</summary>
    public Uri BaseUrl { get; private set; } = null!;

    /// <summary>Gets the webhook signing secret.</summary>
    public string WebhookSecret { get; } = "whsec_" + RandomNumberGenerator.GetHexString(32, lowercase: true);

    /// <summary>Gets the API secret key.</summary>
    public string ApiKey { get; } = "sk_test_" + RandomNumberGenerator.GetHexString(32, lowercase: true);

    /// <summary>Gets the UTC instant captured once per fixture at whole-second precision for Stripe.</summary>
    public DateTimeOffset Now { get; } = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());

    /// <summary>Overrides the account identifier that the key resolves to.</summary>
    /// <param name="accountId">The effective account identifier.</param>
    public void SetEffectiveAccountId(string accountId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        lock (_sync)
        {
            _effectiveAccountId = accountId;
        }
    }

    /// <summary>Skips account reads and then blocks the next one until its request is aborted.</summary>
    /// <param name="skipCount">The number of account reads that pass before the blocked one.</param>
    /// <remarks>
    /// Each request signals <see cref="WaitForAccountPauseCanceledAsync"/> only when
    /// the blocked handler observes cancellation, so a test can prove the caller
    /// canceled before any provider create was dispatched.
    /// </remarks>
    public void PauseAccountReadAfter(int skipCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(skipCount);
        lock (_sync)
        {
            _accountPauseSkipRemaining = skipCount;
            _accountPauseArmed = true;
        }
    }

    /// <summary>Blocks the next checkout-session create response until its request is aborted.</summary>
    /// <remarks>
    /// The session is created or replayed and its JSON computed before the pause,
    /// so an aborted request models an in-flight POST whose outcome escaped.
    /// </remarks>
    public void PauseNextSessionCreateResponse()
    {
        lock (_sync)
        {
            _sessionCreatePauseArmed = true;
        }
    }

    /// <summary>Waits for the blocked account read to enter its pause.</summary>
    /// <param name="cancellationToken">Operation cancellation.</param>
    /// <returns>The pause-entry task; throws <see cref="TimeoutException"/> after 30 seconds.</returns>
    /// <remarks>
    /// The signal is set when the request is already blocked before its provider
    /// read returns, so a test can stop the host only after preflight entry.
    /// </remarks>
    public Task WaitForAccountPauseEnteredAsync(CancellationToken cancellationToken)
    {
        TaskCompletionSource signal;
        lock (_sync)
        {
            signal = _accountPauseEntered;
        }

        return signal.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
    }

    /// <summary>Waits for the blocked account read to observe request cancellation.</summary>
    /// <param name="cancellationToken">Operation cancellation.</param>
    /// <returns>The abort-observation task; throws <see cref="TimeoutException"/> after 30 seconds.</returns>
    public Task WaitForAccountPauseCanceledAsync(CancellationToken cancellationToken)
    {
        TaskCompletionSource signal;
        lock (_sync)
        {
            signal = _accountPauseCanceled;
        }

        return signal.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
    }

    /// <summary>Waits for the blocked create response to observe request cancellation.</summary>
    /// <param name="cancellationToken">Operation cancellation.</param>
    /// <returns>The abort-observation task; throws <see cref="TimeoutException"/> after 30 seconds.</returns>
    public Task WaitForSessionCreatePauseCanceledAsync(CancellationToken cancellationToken)
    {
        TaskCompletionSource signal;
        lock (_sync)
        {
            signal = _sessionCreatePauseCanceled;
        }

        return signal.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
    }

    /// <summary>Disarms every provider pause and recreates its abort signal.</summary>
    public void ResetPauses()
    {
        lock (_sync)
        {
            _accountPauseArmed = false;
            _accountPauseSkipRemaining = 0;
            _sessionCreatePauseArmed = false;
            _accountPauseCanceled = NewPauseSignal();
            _accountPauseEntered = NewPauseSignal();
            _sessionCreatePauseCanceled = NewPauseSignal();
        }
    }

    /// <inheritdoc/>
    public async ValueTask InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder();
        _ = builder.Logging.ClearProviders();
        _ = builder.WebHost.UseUrls("http://127.0.0.1:0");
        var application = builder.Build();
        try
        {
            MapEndpoints(application);
            await application.StartAsync(TestContext.Current.CancellationToken).ConfigureAwait(false);
            BaseUrl = BoundLoopback.Read(application, Uri.UriSchemeHttp);
            _app = application;
        }
        catch (Exception failure)
        {
            await CommerceFixtureCleanup.AfterFailureAsync(failure, application).ConfigureAwait(false);
            throw;
        }
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        var app = _app;
        if (app is null)
        {
            return;
        }

        _app = null;
        using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await CommerceFixtureCleanup.StopAndDisposeAsync(app, shutdown.Token).ConfigureAwait(false);
    }

    /// <summary>Gets the committed checkout state for an order.</summary>
    /// <param name="orderId">The order identifier.</param>
    /// <returns>The provider state.</returns>
    public ProviderState State(Guid orderId)
    {
        lock (_sync)
        {
            return _byOrder[orderId.ToString("D")];
        }
    }

    /// <summary>Marks the provider session and invoice paid for the current period.</summary>
    /// <param name="orderId">The order identifier.</param>
    /// <param name="periodEnd">The authoritative paid-through instant.</param>
    public void MarkPaid(Guid orderId, DateTimeOffset periodEnd)
    {
        lock (_sync)
        {
            var state = _byOrder[orderId.ToString("D")] with { Paid = true, PeriodEnd = periodEnd, Refunded = false };
            Update(state);
        }
    }

    /// <summary>Marks the provider session and invoice unpaid.</summary>
    /// <param name="orderId">The order identifier.</param>
    public void MarkUnpaid(Guid orderId)
    {
        lock (_sync)
        {
            Update(_byOrder[orderId.ToString("D")] with { Paid = false, PeriodEnd = null });
        }
    }

    /// <summary>Marks the provider invoice refunded.</summary>
    /// <param name="orderId">The order identifier.</param>
    /// <param name="refunded">The provider fact.</param>
    public void SetRefunded(Guid orderId, bool refunded)
    {
        lock (_sync)
        {
            Update(_byOrder[orderId.ToString("D")] with { Refunded = refunded });
        }
    }

    /// <summary>Marks the provider charge disputed.</summary>
    /// <param name="orderId">The order identifier.</param>
    /// <param name="disputed">The provider fact.</param>
    public void SetDisputed(Guid orderId, bool disputed)
    {
        lock (_sync)
        {
            Update(_byOrder[orderId.ToString("D")] with { Disputed = disputed });
        }
    }

    /// <summary>Sets the reported provider dispute status for the order's charge.</summary>
    /// <param name="orderId">The order identifier.</param>
    /// <param name="status">The Stripe-shaped dispute status.</param>
    public void SetDisputeStatus(Guid orderId, string status)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(status);
        lock (_sync)
        {
            Update(_byOrder[orderId.ToString("D")] with { Disputed = true, DisputeStatus = status });
        }
    }

    /// <summary>Overrides the provider checkout-session creation instant.</summary>
    /// <param name="orderId">The order identifier.</param>
    /// <param name="createdAt">The authoritative creation instant.</param>
    public void SetSessionCreated(Guid orderId, DateTimeOffset createdAt)
    {
        lock (_sync)
        {
            UpdateControls(orderId, controls => controls with { SessionCreatedAt = createdAt });
        }
    }

    /// <summary>Seeds non-matching provider sessions so recovery must paginate through them.</summary>
    /// <param name="orderId">The order whose window owns the seeded sessions.</param>
    /// <param name="count">The number of distinct non-matching sessions to seed.</param>
    /// <param name="firstCreated">The first seeded creation instant; each subsequent session is one second later.</param>
    /// <returns>The seeded session identifiers in creation order.</returns>
    public IReadOnlyList<string> SeedSessionPageNoise(Guid orderId, int count, DateTimeOffset? firstCreated = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        lock (_sync)
        {
            var orderKey = orderId.ToString("D");
            var created = firstCreated ?? DateTimeOffset.UtcNow.AddHours(-2);
            var ids = new List<string>(count);
            for (var index = 0; index < count; index++)
            {
                var id = "cs_noise_" + orderId.ToString("N") + "_" +
                         _seededSessions.Count.ToString("D6", CultureInfo.InvariantCulture);
                var sessionCreated = created.AddSeconds(index);
                ids.Add(id);
                _seededSessions.Add(new SeededSession(
                    orderKey,
                    id,
                    sessionCreated.ToUnixTimeSeconds(),
                    NoiseSessionJson(id, sessionCreated),
                    SubscriptionId: null));
            }

            return ids;
        }
    }

    /// <summary>Seeds binding-rejected subscriptions ahead of the real one so search must paginate.</summary>
    /// <param name="orderId">The order whose metadata the decoys claim.</param>
    /// <param name="count">The number of decoy subscriptions to seed.</param>
    /// <returns>The seeded subscription identifiers in search order.</returns>
    public IReadOnlyList<string> SeedSubscriptionSearchNoise(Guid orderId, int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        lock (_sync)
        {
            var state = _byOrder[orderId.ToString("D")];
            var ids = new List<string>(count);
            for (var index = 0; index < count; index++)
            {
                var id = "sub_search_noise_" + orderId.ToString("N") + "_" +
                         index.ToString("D6", CultureInfo.InvariantCulture);
                ids.Add(id);
                _seededSubscriptions.Add(new SeededSubscription(
                    orderId.ToString("D"),
                    SearchNoiseSubscriptionJson(state, id)));
            }

            return ids;
        }
    }

    /// <summary>Seeds sessions on the order's subscription that must be paged through before the real session.</summary>
    /// <param name="orderId">The order whose subscription owns the seeded pages.</param>
    /// <param name="count">The number of non-matching subscription sessions to seed.</param>
    /// <param name="firstCreated">The first seeded creation instant; each subsequent session is one second later.</param>
    /// <returns>The seeded session identifiers in creation order.</returns>
    public IReadOnlyList<string> SeedSubscriptionSessionPageNoise(
        Guid orderId,
        int count,
        DateTimeOffset? firstCreated = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        lock (_sync)
        {
            var orderKey = orderId.ToString("D");
            var state = _byOrder[orderKey];
            var created = firstCreated ?? DateTimeOffset.UtcNow.AddHours(-2);
            var ids = new List<string>(count);
            for (var index = 0; index < count; index++)
            {
                var id = "cs_filtered_noise_" + orderId.ToString("N") + "_" +
                         index.ToString("D6", CultureInfo.InvariantCulture);
                var sessionCreated = created.AddSeconds(index);
                ids.Add(id);
                _seededSessions.Add(new SeededSession(
                    orderKey,
                    id,
                    sessionCreated.ToUnixTimeSeconds(),
                    FilteredNoiseSessionJson(state, id, sessionCreated),
                    state.SubscriptionId));
            }

            return ids;
        }
    }

    /// <summary>Gets the subscription-search page tokens requested so far.</summary>
    /// <returns>The requested page tokens in request order, empty for a first page.</returns>
    public IReadOnlyList<string> SubscriptionSearchPages()
    {
        lock (_sync)
        {
            return [.. _subscriptionSearchPages];
        }
    }

    /// <summary>Gets the filtered session-list cursors requested so far.</summary>
    /// <returns>The requested starting-after cursor identifiers in request order.</returns>
    public IReadOnlyList<string> FilteredSessionScanCursors()
    {
        lock (_sync)
        {
            return [.. _filteredSessionScanStartingAfterRequests];
        }
    }

    /// <summary>Makes unfiltered session scans repeat a page ending at the cursor instead of advancing.</summary>
    /// <param name="cursorSessionId">The exact starting-after cursor to stall.</param>
    /// <remarks>Only the named cursor stalls, so unrelated concurrent provider scans are unaffected.</remarks>
    public void StallSessionScanAfter(string cursorSessionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cursorSessionId);
        lock (_sync)
        {
            _ = _stalledSessionScanCursors.Add(cursorSessionId);
        }
    }

    /// <summary>Stops stalling the named unfiltered session scan cursor.</summary>
    /// <param name="cursorSessionId">The exact starting-after cursor to release.</param>
    public void ClearSessionScanStall(string cursorSessionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cursorSessionId);
        lock (_sync)
        {
            _ = _stalledSessionScanCursors.Remove(cursorSessionId);
        }
    }

    /// <summary>Counts stalled pages served for the named unfiltered session scan cursor.</summary>
    /// <param name="cursorSessionId">The exact starting-after cursor to inspect.</param>
    /// <returns>The number of stalled pages served for the cursor.</returns>
    public int SessionScanStallCount(string cursorSessionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cursorSessionId);
        lock (_sync)
        {
            return _stalledSessionScanServes.TryGetValue(cursorSessionId, out var served) ? served : 0;
        }
    }

    /// <summary>Gets the unfiltered session scan cursors requested so far.</summary>
    /// <returns>The requested starting-after cursor identifiers in request order.</returns>
    public IReadOnlyList<string> SessionScanCursors()
    {
        lock (_sync)
        {
            return [.. _sessionScanStartingAfterRequests];
        }
    }

    /// <summary>Adds a second binding-matching session so recovery sees conflicting provider evidence.</summary>
    /// <param name="orderId">The order identifier.</param>
    public void AddBoundSessionAlias(Guid orderId)
    {
        lock (_sync)
        {
            var state = _byOrder[orderId.ToString("D")];
            var id = "cs_alias_" + orderId.ToString("N");
            var created = DateTimeOffset.UtcNow;
            _seededSessions.Add(new SeededSession(
                orderId.ToString("D"),
                id,
                created.ToUnixTimeSeconds(),
                AliasSessionJson(state, id, created),
                state.SubscriptionId));
        }
    }

    /// <summary>Removes every seeded alias and noise session for an order.</summary>
    /// <param name="orderId">The order identifier.</param>
    public void ClearSeededSessions(Guid orderId)
    {
        lock (_sync)
        {
            var orderKey = orderId.ToString("D");
            _ = _seededSessions.RemoveAll(session => string.Equals(session.OrderKey, orderKey, StringComparison.Ordinal));
            _ = _seededSubscriptions.RemoveAll(subscription => string.Equals(subscription.OrderKey, orderKey, StringComparison.Ordinal));
        }
    }

    /// <summary>Removes every provider object and recorded state for an order, modelling a provider with no session.</summary>
    /// <param name="orderId">The order identifier.</param>
    /// <remarks>
    /// The session, subscription, invoice, idempotency mapping, create
    /// attempts and provider-side bookkeeping all disappear together, so a
    /// later create for the order is genuinely new provider state rather than
    /// a replay of the forgotten session.
    /// </remarks>
    /// <exception cref="InvalidOperationException">The provider has no session for the order.</exception>
    public void ForgetProviderSession(Guid orderId)
    {
        lock (_sync)
        {
            var orderKey = orderId.ToString("D");
            if (!_byOrder.Remove(orderKey, out var state))
            {
                throw new InvalidOperationException("The provider has no session for the order.");
            }

            _ = _bySession.Remove(state.SessionId);
            _ = _bySubscription.Remove(state.SubscriptionId);
            _ = _byInvoice.Remove(state.InvoiceId);
            foreach (var key in _idempotentSessions
                         .Where(pair => string.Equals(pair.Value, state.SessionId, StringComparison.Ordinal))
                         .Select(static pair => pair.Key)
                         .ToArray())
            {
                _ = _idempotentSessions.Remove(key);
            }

            _ = _seededSessions.RemoveAll(session => string.Equals(session.OrderKey, orderKey, StringComparison.Ordinal));
            _ = _seededSubscriptions.RemoveAll(subscription => string.Equals(subscription.OrderKey, orderKey, StringComparison.Ordinal));
            _ = _createForms.Remove(orderKey);
            _ = _sessionCreateIdempotencyKeys.Remove(orderKey);
            _ = _sessionCreateFailures.Remove(orderKey);
            _ = _paymentIntentReads.Remove(orderKey);
            _ = _controls.Remove(orderKey);
            foreach (var key in _renewalInvoices
                         .Where(pair => pair.Value.OrderId == orderId)
                         .Select(static pair => pair.Key)
                         .ToArray())
            {
                _ = _renewalInvoices.Remove(key);
            }
        }
    }

    /// <summary>Hides the order's real provider session from list responses while keeping its state readable.</summary>
    /// <param name="orderId">The order identifier.</param>
    public void HideSession(Guid orderId)
    {
        lock (_sync)
        {
            var state = _byOrder[orderId.ToString("D")];
            _ = _bySession.Remove(state.SessionId);
        }
    }

    /// <summary>Restores a hidden order session to list and get responses.</summary>
    /// <param name="orderId">The order identifier.</param>
    public void ShowSession(Guid orderId)
    {
        lock (_sync)
        {
            Update(_byOrder[orderId.ToString("D")]);
        }
    }

    /// <summary>Changes a session line item to a different price without changing the total.</summary>
    /// <param name="orderId">The order identifier.</param>
    /// <param name="priceId">The replacement provider price identifier.</param>
    public void SetSessionPriceId(Guid orderId, string priceId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(priceId);
        lock (_sync)
        {
            var key = orderId.ToString("D");
            var state = _byOrder[key];
            var updated = state with
            {
                PriceIds = [priceId, .. state.PriceIds.Skip(1)],
            };
            _byOrder[key] = updated;
            _bySession[updated.SessionId] = updated;
            _bySubscription[updated.SubscriptionId] = updated;
            _byInvoice[updated.InvoiceId] = updated;
        }
    }

    /// <summary>Overrides the provider-reported checkout session total to exercise price binding.</summary>
    /// <param name="orderId">The order identifier.</param>
    /// <param name="amountMinor">The provider-reported total in minor units.</param>
    public void SetSessionAmountMinor(Guid orderId, long amountMinor)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(amountMinor);
        lock (_sync)
        {
            Update(_byOrder[orderId.ToString("D")] with { AmountMinor = amountMinor });
        }
    }

    /// <summary>Switches the paid current invoice to a PaymentIntent-backed funding reference.</summary>
    /// <param name="orderId">The order identifier.</param>
    /// <param name="enabled">Whether the invoice payment is PaymentIntent-backed.</param>
    public void UsePaymentIntentBackedPayment(Guid orderId, bool enabled = true)
    {
        lock (_sync)
        {
            UpdateControls(orderId, controls => controls with { PaymentIntentBacked = enabled });
        }
    }

    /// <summary>Overrides the invoice-payment amount applied to the settled invoice.</summary>
    /// <param name="orderId">The order identifier.</param>
    /// <param name="amountMinor">The provider-reported applied amount in minor units.</param>
    public void SetInvoicePaymentAmountMinor(Guid orderId, long amountMinor)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(amountMinor);
        lock (_sync)
        {
            UpdateControls(orderId, controls => controls with { InvoicePaymentAmountMinor = amountMinor });
        }
    }

    /// <summary>Sets independent invoice header and recurring line-item periods.</summary>
    /// <param name="orderId">The order identifier.</param>
    /// <param name="headerStart">The invoice header period start.</param>
    /// <param name="headerEnd">The invoice header period end.</param>
    /// <param name="lineStart">The recurring line period start.</param>
    /// <param name="lineEnd">The recurring line period end.</param>
    public void SetInvoicePeriods(
        Guid orderId,
        DateTimeOffset headerStart,
        DateTimeOffset headerEnd,
        DateTimeOffset lineStart,
        DateTimeOffset lineEnd)
    {
        lock (_sync)
        {
            UpdateControls(orderId, controls => controls with
            {
                HeaderStart = headerStart,
                HeaderEnd = headerEnd,
                LineStart = lineStart,
                LineEnd = lineEnd,
            });
        }
    }

    /// <summary>Adds a distinct open renewal invoice as the subscription's latest invoice.</summary>
    /// <param name="orderId">The order identifier.</param>
    /// <param name="headerStart">The renewal invoice header period start.</param>
    /// <param name="headerEnd">The renewal invoice header period end.</param>
    /// <param name="lineStart">The renewal recurring line period start.</param>
    /// <param name="lineEnd">The renewal recurring line period end.</param>
    public void OpenLatestRenewal(
        Guid orderId,
        DateTimeOffset headerStart,
        DateTimeOffset headerEnd,
        DateTimeOffset lineStart,
        DateTimeOffset lineEnd)
    {
        lock (_sync)
        {
            var invoiceId = "in_renewal_" + orderId.ToString("N");
            _renewalInvoices[invoiceId] = new RenewalInvoice(orderId, invoiceId, headerStart, headerEnd, lineStart, lineEnd);
            UpdateControls(orderId, controls => controls with { RenewalInvoiceId = invoiceId });
        }
    }

    /// <summary>Marks the current latest renewal invoice paid for the future period.</summary>
    /// <param name="orderId">The order identifier.</param>
    /// <exception cref="InvalidOperationException">The order has no open renewal invoice.</exception>
    public void MarkLatestRenewalPaid(Guid orderId)
    {
        lock (_sync)
        {
            var renewalId = Controls(orderId).RenewalInvoiceId
                ?? throw new InvalidOperationException("The order has no open renewal invoice.");
            _renewalInvoices[renewalId] = _renewalInvoices[renewalId] with { Paid = true };
        }
    }

    /// <summary>Omits the inline payments list from invoice responses.</summary>
    /// <param name="orderId">The order identifier.</param>
    /// <param name="omitted">Whether invoices omit their inline payments.</param>
    public void SetInlineInvoicePaymentsOmitted(Guid orderId, bool omitted = true)
    {
        lock (_sync)
        {
            UpdateControls(orderId, controls => controls with { OmitInvoicePayments = omitted });
        }
    }

    /// <summary>Splits the invoice payment list across two provider pages.</summary>
    /// <param name="orderId">The order identifier.</param>
    /// <param name="split">Whether the payment list is paginated.</param>
    public void SetInvoicePaymentsSplitAcrossPages(Guid orderId, bool split = true)
    {
        lock (_sync)
        {
            UpdateControls(orderId, controls => controls with { SplitInvoicePayments = split });
        }
    }

    /// <summary>Sets the checkout session's expiry relative to the wall clock.</summary>
    /// <param name="orderId">The order identifier.</param>
    /// <param name="expired">Whether the session has already expired.</param>
    public void SetSessionExpired(Guid orderId, bool expired = true)
    {
        lock (_sync)
        {
            UpdateControls(orderId, controls => controls with
            {
                SessionExpiresAt = expired ? DateTimeOffset.UtcNow.AddMinutes(-5) : null,
            });
        }
    }

    /// <summary>Hides subscriptions from search while leaving their checkout sessions visible.</summary>
    /// <param name="orderId">The order identifier.</param>
    /// <param name="hidden">Whether subscription search returns no result for the order.</param>
    public void SetSubscriptionSearchHidden(Guid orderId, bool hidden = true)
    {
        lock (_sync)
        {
            UpdateControls(orderId, controls => controls with { HideSubscriptionSearch = hidden });
        }
    }

    /// <summary>Gets the last checkout-session create form for an order.</summary>
    /// <param name="orderId">The order identifier.</param>
    /// <returns>The last submitted form fields; empty when none was recorded.</returns>
    public IReadOnlyDictionary<string, string> LastSessionCreateForm(Guid orderId)
    {
        lock (_sync)
        {
            return _createForms.TryGetValue(orderId.ToString("D"), out var forms) && forms.Count > 0
                ? new Dictionary<string, string>(forms[^1], StringComparer.Ordinal)
                : [with(StringComparer.Ordinal)];
        }
    }

    /// <summary>Counts checkout-session create requests for an order, including idempotent replays.</summary>
    /// <param name="orderId">The order identifier.</param>
    /// <returns>The number of POST /v1/checkout/sessions requests recorded for the order.</returns>
    public int SessionCreateAttemptCount(Guid orderId)
    {
        lock (_sync)
        {
            return _createForms.TryGetValue(orderId.ToString("D"), out var forms) ? forms.Count : 0;
        }
    }

    /// <summary>Gets the Idempotency-Key header of every checkout-session create attempt for an order.</summary>
    /// <param name="orderId">The order identifier.</param>
    /// <returns>The recorded header values in request order; failed attempts included.</returns>
    public IReadOnlyList<string> SessionCreateIdempotencyKeys(Guid orderId)
    {
        lock (_sync)
        {
            return _sessionCreateIdempotencyKeys.TryGetValue(orderId.ToString("D"), out var keys)
                ? [.. keys]
                : [];
        }
    }

    /// <summary>Counts PaymentIntent reads for an order.</summary>
    /// <param name="orderId">The order identifier.</param>
    /// <returns>The number of PaymentIntent objects fetched for the order.</returns>
    public int PaymentIntentReadCount(Guid orderId)
    {
        lock (_sync)
        {
            return _paymentIntentReads.TryGetValue(orderId.ToString("D"), out var reads) ? reads : 0;
        }
    }

    /// <summary>Fails the next checkout-session create request for an order with a transient provider response.</summary>
    /// <param name="orderId">The order identifier.</param>
    /// <param name="statusCode">The transient HTTP status to return; defaults to 503.</param>
    /// <param name="shouldRetry">Optional Stripe-Should-Retry guidance for the response.</param>
    /// <remarks>The request is still recorded before it fails, so tests can bound create sends exactly.</remarks>
    public void FailNextSessionCreate(Guid orderId, int statusCode = 503, bool? shouldRetry = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(statusCode, 400);
        lock (_sync)
        {
            _sessionCreateFailures[orderId.ToString("D")] = new SessionCreateFailure(statusCode, shouldRetry);
        }
    }

    /// <summary>Counts checkout-session create attempts for an order.</summary>
    /// <param name="orderId">The order identifier.</param>
    /// <returns>The provider create count.</returns>
    public int CreateCount(Guid orderId)
    {
        lock (_sync)
        {
            return _byOrder.TryGetValue(orderId.ToString("D"), out var state) ? state.CreateCount : 0;
        }
    }

    /// <summary>Creates a signed Stripe webhook payload for the order's current binding.</summary>
    /// <param name="eventId">The provider event identifier.</param>
    /// <param name="type">The provider event type.</param>
    /// <param name="orderId">The order identifier.</param>
    /// <param name="objectType">The event object type.</param>
    /// <returns>The raw JSON body.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The event object type is not supported.</exception>
    /// <exception cref="InvalidOperationException">The provider object is missing.</exception>
    public string WebhookPayload(string eventId, string type, Guid orderId, string objectType)
    {
        var state = State(orderId);
        string? renewalInvoiceId;
        lock (_sync)
        {
            renewalInvoiceId = Controls(orderId).RenewalInvoiceId;
        }

        var data = objectType switch
        {
            "checkout.session" => SessionJson(state.SessionId),
            "invoice" => InvoiceJson(renewalInvoiceId ?? state.InvoiceId),
            "subscription" => SubscriptionJson(state.SubscriptionId),
            "charge" => ChargeJson(ChargeId(state), state),
            "refund" => RefundJson(state),
            "dispute" => DisputeJson(state),
            _ => throw new ArgumentOutOfRangeException(nameof(objectType)),
        };
        var root = new JsonObject
        {
            ["id"] = eventId,
            ["object"] = "event",
            ["api_version"] = "2025-10-29.clover",
            ["created"] = Now.ToUnixTimeSeconds(),
            ["livemode"] = false,
            ["type"] = type,
            ["account"] = AccountId,
            ["request"] = null,
            ["data"] = new JsonObject
            {
                ["object"] = JsonNode.Parse(data ?? throw new InvalidOperationException("The provider object is missing.")),
            },
        };
        return root.ToJsonString(_json);
    }

    /// <summary>Builds a signed-payload checkout session that claims payment while authoritative state stays unpaid.</summary>
    /// <param name="eventId">The provider event identifier.</param>
    /// <param name="type">The provider event type.</param>
    /// <param name="orderId">The order identifier.</param>
    /// <returns>The raw JSON body.</returns>
    public string PaidCheckoutSessionWebhookPayload(string eventId, string type, Guid orderId)
    {
        var state = State(orderId);
        var paid = state with { Paid = true, PeriodEnd = Now.AddMonths(1) };
        var root = new JsonObject
        {
            ["id"] = eventId,
            ["object"] = "event",
            ["api_version"] = "2025-10-29.clover",
            ["created"] = Now.ToUnixTimeSeconds(),
            ["livemode"] = false,
            ["type"] = type,
            ["account"] = AccountId,
            ["request"] = null,
            ["data"] = new JsonObject
            {
                ["object"] = JsonNode.Parse(SessionJson(paid)),
            },
        };
        return root.ToJsonString(_json);
    }

    /// <summary>Signs a raw webhook body with the configured endpoint secret.</summary>
    /// <param name="rawBody">The exact raw body.</param>
    /// <param name="timestamp">The signature timestamp.</param>
    /// <returns>The Stripe-Signature header value.</returns>
    public string SignatureHeader(string rawBody, DateTimeOffset timestamp)
    {
        var signed = timestamp.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture) + "." + rawBody;
        var digest = HMACSHA256.HashData(Encoding.UTF8.GetBytes(WebhookSecret), Encoding.UTF8.GetBytes(signed));
        return "t=" + timestamp.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture) + ",v1=" + Convert.ToHexStringLower(digest);
    }

    private void MapEndpoints(WebApplication application)
    {
        _ = application.MapGet("/v1/prices/{id}", (string id) => PriceJson(id) is { } json ? Results.Content(json, "application/json") : StripeError("resource_missing", status: 404));
        _ = application.MapPost("/v1/checkout/sessions", CreateSessionAsync);
        _ = application.MapGet("/v1/checkout/sessions/{id}", (string id) => SessionJson(id) is { } json ? Results.Content(json, "application/json") : StripeError("resource_missing", status: 404));
        _ = application.MapGet("/v1/checkout/sessions/{id}/line_items", (string id) => SessionLineItemsPayload(id) is { } json ? Results.Content(json, "application/json") : StripeError("resource_missing", status: 404));
        _ = application.MapGet("/v1/checkout/sessions", (HttpRequest request) => Results.Content(SessionListJson(request.Query), "application/json"));
        _ = application.MapGet("/v1/subscriptions/{id}", (string id) => SubscriptionJson(id) is { } json ? Results.Content(json, "application/json") : StripeError("resource_missing", status: 404));
        _ = application.MapGet("/v1/subscriptions/search", (HttpRequest request) => Results.Content(
            SubscriptionSearchJson(
                request.Query["query"].ToString(),
                request.Query["page"].ToString(),
                request.Query["limit"].ToString()),
            "application/json"));
        _ = application.MapGet("/v1/invoices/{id}", (string id) => InvoiceJson(id) is { } json ? Results.Content(json, "application/json") : StripeError("resource_missing", status: 404));
        _ = application.MapGet("/v1/invoices", (HttpRequest request) => Results.Content(InvoiceListJson(request.Query["subscription"].ToString()), "application/json"));
        _ = application.MapGet(
            "/v1/invoice_payments",
            (HttpRequest request) => Results.Content(
                InvoicePaymentsListJson(
                    request.Query["invoice"].ToString(),
                    request.Query["starting_after"].ToString()),
                "application/json"));
        _ = application.MapGet("/v1/charges/{id}", (string id) => ChargeJson(id) is { } json ? Results.Content(json, "application/json") : StripeError("resource_missing", status: 404));
        _ = application.MapGet("/v1/payment_intents/{id}", (string id) => PaymentIntentJson(id) is { } json ? Results.Content(json, "application/json") : StripeError("resource_missing", status: 404));
        _ = application.MapGet("/v1/disputes", (HttpRequest request) => Results.Content(DisputeListJson(request.Query["charge"].ToString()), "application/json"));
        _ = application.MapGet("/v1/account", AccountAsync);
        _ = application.MapGet("/v1/customers/{id}", (string id) => Results.Content(CustomerJson(id), "application/json"));
        _ = application.MapGet("/v1/refunds", (HttpRequest request) => Results.Content(RefundListJson(request.Query["charge"].ToString()), "application/json"));
    }

    private JsonObject InvoicePaymentsNode(ProviderState state) => new()
    {
        ["object"] = "list",
        ["has_more"] = false,
        ["data"] = new JsonArray(InvoicePaymentNode(state)),
    };

    private JsonObject InvoicePaymentNode(ProviderState state)
    {
        var controls = Controls(state.OrderId);
        var amountPaid = controls.InvoicePaymentAmountMinor ?? (state.Paid ? state.AmountMinor : 0);
        var payment = controls.PaymentIntentBacked
            ? new JsonObject
            {
                ["type"] = "payment_intent",
                ["payment_intent"] = PaymentIntentId(state),
            }
            : new JsonObject
            {
                ["type"] = "charge",
                ["charge"] = ChargeId(state),
                ["payment_intent"] = PaymentIntentId(state),
            };
        return new JsonObject
        {
            ["id"] = "inpay_" + state.OrderId.ToString("N"),
            ["object"] = "invoice_payment",
            ["status"] = state.Paid ? "paid" : "open",
            ["amount_paid"] = amountPaid,
            ["amount_requested"] = state.AmountMinor,
            ["currency"] = "usd",
            ["invoice"] = state.InvoiceId,
            ["livemode"] = false,
            ["payment"] = payment,
        };
    }

#pragma warning disable SA1204 // Static provider helpers remain grouped with their invoice builders.
    private static JsonObject OpenInvoicePaymentNode(ProviderState state) => new()
    {
        ["id"] = "inpay_open_" + state.OrderId.ToString("N"),
        ["object"] = "invoice_payment",
        ["status"] = "open",
        ["amount_paid"] = 0,
        ["amount_requested"] = state.AmountMinor,
        ["currency"] = "usd",
        ["invoice"] = state.InvoiceId,
        ["livemode"] = false,
        ["payment"] = null,
    };

    private static JsonObject InvoiceLinesNode(ProviderState state, long start, long end)
    {
        var data = new JsonArray();
        for (var index = 0; index < state.PriceIds.Count; index++)
        {
            var priceId = state.PriceIds[index];
            var amount = Amount(priceId);
            data.Add(new JsonObject
            {
                ["id"] = "il_" + state.OrderId.ToString("N") + "_" + index.ToString(CultureInfo.InvariantCulture),
                ["object"] = "line_item",
                ["amount"] = amount,
                ["currency"] = "usd",
                ["period"] = new JsonObject { ["start"] = start, ["end"] = end },
                ["quantity"] = 1,
                ["parent"] = new JsonObject
                {
                    ["type"] = "subscription_item_details",
                    ["subscription_item_details"] = new JsonObject
                    {
                        ["subscription"] = state.SubscriptionId,
                        ["subscription_item"] = "si_" + state.OrderId.ToString("N") + "_" + index.ToString(CultureInfo.InvariantCulture),
                        ["proration"] = false,
                    },
                },
                ["pricing"] = new JsonObject
                {
                    ["type"] = "price_details",
                    ["price_details"] = new JsonObject
                    {
                        ["price"] = priceId,
                        ["product"] = "prod_commerce_fixture",
                    },
                    ["unit_amount_decimal"] = amount.ToString(CultureInfo.InvariantCulture),
                },
            });
        }

        return new JsonObject
        {
            ["object"] = "list",
            ["has_more"] = false,
            ["data"] = data,
        };
    }

    private static JsonObject PriceNode(string id) => new()
    {
        ["id"] = id,
        ["object"] = "price",
        ["active"] = true,
        ["type"] = "recurring",
        ["currency"] = "usd",
        ["unit_amount"] = Amount(id),
        ["recurring"] = new JsonObject { ["interval"] = "month", ["interval_count"] = 1 },
        ["livemode"] = false,
        ["product"] = "prod_commerce_fixture",
    };

    private static JsonArray SubscriptionItemsNode(ProviderState state, long start, long end)
    {
        var data = new JsonArray();
        for (var index = 0; index < state.PriceIds.Count; index++)
        {
            data.Add(new JsonObject
            {
                ["id"] = "si_" + state.OrderId.ToString("N") + "_" + index.ToString(CultureInfo.InvariantCulture),
                ["object"] = "subscription_item",
                ["quantity"] = 1,
                ["price"] = PriceNode(state.PriceIds[index]),
                ["current_period_start"] = start,
                ["current_period_end"] = end,
            });
        }

        return data;
    }

    private static long Amount(string priceId) => priceId switch
    {
        SharedPriceId => 1000,
        SameTotalAlternatePriceId => 1000,
        DedicatedPriceId => 3000,
        ReplicaPriceId => 500,
        _ => 0,
    };

    private static List<string> ReadLinePrices(IFormCollection form)
    {
        var lineFields = form.Keys.Count(key => key.StartsWith("line_items[", StringComparison.Ordinal));
        if (lineFields % 2 != 0)
        {
            return [];
        }

        var prices = new List<string>(lineFields / 2);
        for (var index = 0; index < lineFields / 2; index++)
        {
            var field = "line_items[" + index.ToString(CultureInfo.InvariantCulture) + "]";
            var price = form[field + "[price]"];
            var quantity = form[field + "[quantity]"];
            if (price.Count != 1 || quantity.Count != 1 || !string.Equals(quantity[0], "1", StringComparison.Ordinal)
                || price[0] is not { } priceId || Amount(priceId) == 0)
            {
                return [];
            }

            prices.Add(priceId);
        }

        return prices;
    }

    private async Task<IResult> AccountAsync(CancellationToken cancellationToken)
    {
        TaskCompletionSource? signal = null;
        TaskCompletionSource? entered = null;
        lock (_sync)
        {
            if (_accountPauseArmed)
            {
                if (_accountPauseSkipRemaining > 0)
                {
                    _accountPauseSkipRemaining--;
                }
                else
                {
                    _accountPauseArmed = false;
                    signal = _accountPauseCanceled;
                    entered = _accountPauseEntered;
                }
            }
        }

        if (signal is not null)
        {
            // Confirm pause entry before blocking so a test can act on the
            // in-flight preflight read instead of guessing from other state.
            _ = entered?.TrySetResult();
            await WaitForAbortAsync(signal, cancellationToken).ConfigureAwait(false);
        }

        return Results.Content(AccountJson(), "application/json");
    }

    private async Task PauseSessionCreateResponseIfArmedAsync(CancellationToken cancellationToken)
    {
        TaskCompletionSource? signal = null;
        lock (_sync)
        {
            if (_sessionCreatePauseArmed)
            {
                _sessionCreatePauseArmed = false;
                signal = _sessionCreatePauseCanceled;
            }
        }

        if (signal is not null)
        {
            await WaitForAbortAsync(signal, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task WaitForAbortAsync(TaskCompletionSource signal, CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            _ = signal.TrySetResult();
            throw;
        }
    }

    private static TaskCompletionSource NewPauseSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private string AccountJson()
    {
        lock (_sync)
        {
            return new JsonObject
            {
                ["id"] = _effectiveAccountId,
                ["object"] = "account",
                ["livemode"] = false,
            }.ToJsonString(_json);
        }
    }

    private static string CustomerJson(string id) => new JsonObject
    {
        ["id"] = id,
        ["object"] = "customer",
        ["livemode"] = false,
    }.ToJsonString();

    private static IResult StripeError(string code, string? parameter = null, int status = 400) =>
        Results.Json(new { error = new { type = "invalid_request_error", code, param = parameter } }, statusCode: status);

    private static IResult StripeModeError(string parameter, string message) =>
        Results.Json(
            new
            {
                error = new
                {
                    type = "invalid_request_error",
                    code = "parameter_invalid",
                    param = parameter,
                    message,
                },
            },
            statusCode: 400);

    private void RecordCreateForm(Guid orderId, IFormCollection form)
    {
        var fields = form.Keys.ToDictionary(
            static key => key,
            key => form[key].ToString(),
            StringComparer.Ordinal);
        lock (_sync)
        {
            var key = orderId.ToString("D");
            if (!_createForms.TryGetValue(key, out var forms))
            {
                forms = [];
                _createForms[key] = forms;
            }

            forms.Add(fields);
        }
    }

    private void RecordSessionCreateIdempotencyKey(Guid orderId, string? idempotencyKey)
    {
        lock (_sync)
        {
            var key = orderId.ToString("D");
            if (!_sessionCreateIdempotencyKeys.TryGetValue(key, out var keys))
            {
                keys = [];
                _sessionCreateIdempotencyKeys[key] = keys;
            }

            keys.Add(idempotencyKey ?? string.Empty);
        }
    }

    private bool TryConsumeSessionCreateFailure(Guid orderId, out SessionCreateFailure failure)
    {
        lock (_sync)
        {
            return _sessionCreateFailures.Remove(orderId.ToString("D"), out failure);
        }
    }

    private void Update(ProviderState state)
    {
        _byOrder[state.OrderId.ToString("D")] = state;
        _bySession[state.SessionId] = state;
        _bySubscription[state.SubscriptionId] = state;
        _byInvoice[state.InvoiceId] = state;
    }

    private async Task<IResult> CreateSessionAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        var form = await request.ReadFormAsync(cancellationToken).ConfigureAwait(false);
        var orderValue = form["client_reference_id"].ToString();
        if (string.IsNullOrWhiteSpace(orderValue))
        {
            orderValue = form["metadata[orderId]"].ToString();
        }

        if (!Guid.TryParse(orderValue, out var orderId))
        {
            return StripeError("parameter_missing", "client_reference_id");
        }

        RecordCreateForm(orderId, form);
        RecordSessionCreateIdempotencyKey(orderId, request.Headers["Idempotency-Key"].ToString());
        if (TryConsumeSessionCreateFailure(orderId, out var failure))
        {
            if (failure.ShouldRetry is { } shouldRetry)
            {
                request.HttpContext.Response.Headers["Stripe-Should-Retry"] = shouldRetry ? "true" : "false";
            }

            return StripeError("api_error", status: failure.StatusCode);
        }

        var subscriptionMode = string.Equals(form["mode"].ToString(), "subscription", StringComparison.Ordinal);
        if (subscriptionMode && form.Keys.Any(static key => key.StartsWith("payment_intent_data", StringComparison.Ordinal)))
        {
            return StripeModeError(
                "payment_intent_data",
                "You cannot use `payment_intent_data` in `subscription` mode. Use `subscription_data` instead.");
        }

        if (subscriptionMode && form.Keys.Any(static key => key.StartsWith("invoice_creation", StringComparison.Ordinal)))
        {
            return StripeModeError(
                "invoice_creation",
                "You cannot use `invoice_creation` in `subscription` mode. Use `subscription_data` instead.");
        }

        var priceIds = ReadLinePrices(form);
        return priceIds.Count == 0
            ? StripeError("parameter_invalid", "line_items")
            : await CreateSessionFromFormAsync(
                request,
                form,
                orderId,
                priceIds,
                cancellationToken).ConfigureAwait(false);
    }

    private Task<IResult> CreateSessionFromFormAsync(
        HttpRequest request,
        IFormCollection form,
        Guid orderId,
        List<string> priceIds,
        CancellationToken cancellationToken) =>
        Guid.TryParse(form["metadata[tenantId]"].ToString(), out var tenantId)
        && Guid.TryParse(form["metadata[subscriptionId]"].ToString(), out var commerceSubscriptionId)
            ? CreateSessionResponseAsync(
                orderId,
                tenantId,
                commerceSubscriptionId,
                priceIds,
                request.Headers["Idempotency-Key"].ToString(),
                cancellationToken)
            : Task.FromResult(StripeError("parameter_invalid", "metadata"));

    private async Task<IResult> CreateSessionResponseAsync(
        Guid orderId,
        Guid tenantId,
        Guid commerceSubscriptionId,
        List<string> priceIds,
        string idempotencyKey,
        CancellationToken cancellationToken)
    {
        var amount = priceIds.Sum(Amount);
        string sessionJson;
        lock (_sync)
        {
            if (_byOrder.TryGetValue(orderId.ToString("D"), out var existing))
            {
                // A replay must present the same idempotency key that created
                // the session; an unmapped or absent key is a provider error,
                // never a silent replay.
                if (string.IsNullOrEmpty(idempotencyKey)
                    || !_idempotentSessions.TryGetValue(idempotencyKey, out var mapped)
                    || !string.Equals(mapped, existing.SessionId, StringComparison.Ordinal))
                {
                    return StripeError("idempotency_error");
                }

                sessionJson = SessionJson(existing);
            }
            else
            {
                var id = "cs_test_" + orderId.ToString("N");
                var state = new ProviderState(
                    orderId,
                    priceIds[0],
                    amount,
                    "cus_test_" + orderId.ToString("N"),
                    id,
                    "sub_test_" + orderId.ToString("N"),
                    "in_test_" + orderId.ToString("N"),
                    Paid: false,
                    PeriodEnd: null,
                    Refunded: false,
                    CreateCount: 1)
                {
                    PriceIds = priceIds,
                    TenantId = tenantId,
                    CommerceSubscriptionId = commerceSubscriptionId,
                    Disputed = false,
                    CreatedAt = DateTimeOffset.UtcNow,
                };
                _byOrder[orderId.ToString("D")] = state;
                _bySession[id] = state;
                _bySubscription[state.SubscriptionId] = state;
                _byInvoice[state.InvoiceId] = state;
                if (!string.IsNullOrEmpty(idempotencyKey))
                {
                    _idempotentSessions[idempotencyKey] = id;
                }

                sessionJson = SessionJson(state);
            }
        }

        await PauseSessionCreateResponseIfArmedAsync(cancellationToken).ConfigureAwait(false);
        return Results.Content(sessionJson, "application/json");
    }

    private string? SessionJson(string id)
    {
        lock (_sync)
        {
            return _bySession.TryGetValue(id, out var state) ? SessionJson(state) : null;
        }
    }

    private string SessionJson(ProviderState state) => new JsonObject
    {
        ["id"] = state.SessionId,
        ["object"] = "checkout.session",
        ["mode"] = "subscription",
        ["status"] = state.Paid ? "complete" : "open",
        ["payment_status"] = state.Paid ? "paid" : "unpaid",
        ["amount_total"] = state.AmountMinor,
        ["currency"] = "usd",
        ["client_reference_id"] = state.OrderId.ToString("D"),
        ["customer"] = state.CustomerId,
        ["subscription"] = state.Paid ? state.SubscriptionId : null,
        ["invoice"] = state.Paid ? state.InvoiceId : null,
        ["url"] = "https://checkout.stripe.test/c/pay/" + state.SessionId,
        ["expires_at"] = (Controls(state.OrderId).SessionExpiresAt ?? _sessionExpiresAt).ToUnixTimeSeconds(),
        ["created"] = SessionCreatedAt(state).ToUnixTimeSeconds(),
        ["livemode"] = false,
        ["metadata"] = new JsonObject
        {
            ["orderId"] = state.OrderId.ToString("D"),
            ["tenantId"] = state.TenantId.ToString("D"),
            ["subscriptionId"] = state.CommerceSubscriptionId.ToString("D"),
        },
    }.ToJsonString(_json);

    private string? SessionLineItemsPayload(string id)
    {
        lock (_sync)
        {
            return _bySession.TryGetValue(id, out var state) ? SessionLineItemsPayload(state) : null;
        }
    }

    private string SessionLineItemsPayload(ProviderState state)
    {
        var data = new JsonArray();
        for (var index = 0; index < state.PriceIds.Count; index++)
        {
            var priceId = state.PriceIds[index];
            var amount = Amount(priceId);
            data.Add(new JsonObject
            {
                ["id"] = "li_" + state.OrderId.ToString("N") + "_" + index.ToString(CultureInfo.InvariantCulture),
                ["object"] = "line_item",
                ["amount"] = amount,
                ["currency"] = "usd",
                ["quantity"] = 1,
                ["price"] = PriceNode(priceId),
            });
        }

        return new JsonObject
        {
            ["object"] = "list",
            ["has_more"] = false,
            ["data"] = data,
        }.ToJsonString(_json);
    }

    private string SearchNoiseSubscriptionJson(ProviderState state, string id) => new JsonObject
    {
        ["id"] = id,
        ["object"] = "subscription",
        ["status"] = "active",
        ["customer"] = state.CustomerId,
        ["current_period_start"] = Now.ToUnixTimeSeconds(),
        ["current_period_end"] = Now.AddMonths(1).ToUnixTimeSeconds(),
        ["latest_invoice"] = null,
        ["currency"] = "usd",
        ["livemode"] = false,
        ["metadata"] = new JsonObject
        {
            ["orderId"] = state.OrderId.ToString("D"),
            ["tenantId"] = Guid.NewGuid().ToString("D"),
            ["subscriptionId"] = Guid.NewGuid().ToString("D"),
        },
        ["items"] = new JsonObject
        {
            ["object"] = "list",
            ["has_more"] = false,
            ["data"] = SubscriptionItemsNode(state, Now.ToUnixTimeSeconds(), Now.AddMonths(1).ToUnixTimeSeconds()),
        },
    }.ToJsonString(_json);

    private string FilteredNoiseSessionJson(ProviderState state, string id, DateTimeOffset created) => new JsonObject
    {
        ["id"] = id,
        ["object"] = "checkout.session",
        ["mode"] = "subscription",
        ["status"] = "open",
        ["payment_status"] = "unpaid",
        ["amount_total"] = state.AmountMinor,
        ["currency"] = "usd",
        ["client_reference_id"] = Guid.NewGuid().ToString("D"),
        ["customer"] = state.CustomerId,
        ["subscription"] = state.SubscriptionId,
        ["invoice"] = null,
        ["url"] = "https://checkout.stripe.test/c/pay/" + id,
        ["expires_at"] = created.AddHours(24).ToUnixTimeSeconds(),
        ["created"] = created.ToUnixTimeSeconds(),
        ["livemode"] = false,
        ["metadata"] = new JsonObject
        {
            ["orderId"] = Guid.NewGuid().ToString("D"),
            ["tenantId"] = Guid.NewGuid().ToString("D"),
            ["subscriptionId"] = Guid.NewGuid().ToString("D"),
        },
    }.ToJsonString(_json);

    private string NoiseSessionJson(string id, DateTimeOffset created) => new JsonObject
    {
        ["id"] = id,
        ["object"] = "checkout.session",
        ["mode"] = "subscription",
        ["status"] = "open",
        ["payment_status"] = "unpaid",
        ["amount_total"] = 999,
        ["currency"] = "usd",
        ["client_reference_id"] = Guid.NewGuid().ToString("D"),
        ["customer"] = "cus_noise_" + id,
        ["subscription"] = null,
        ["invoice"] = null,
        ["url"] = "https://checkout.stripe.test/c/pay/" + id,
        ["expires_at"] = created.AddHours(24).ToUnixTimeSeconds(),
        ["created"] = created.ToUnixTimeSeconds(),
        ["livemode"] = false,
        ["metadata"] = new JsonObject
        {
            ["orderId"] = Guid.NewGuid().ToString("D"),
            ["tenantId"] = Guid.NewGuid().ToString("D"),
            ["subscriptionId"] = Guid.NewGuid().ToString("D"),
        },
    }.ToJsonString(_json);

    private string AliasSessionJson(ProviderState state, string id, DateTimeOffset created) => new JsonObject
    {
        ["id"] = id,
        ["object"] = "checkout.session",
        ["mode"] = "subscription",
        ["status"] = "open",
        ["payment_status"] = "unpaid",
        ["amount_total"] = state.AmountMinor,
        ["currency"] = "usd",
        ["client_reference_id"] = state.OrderId.ToString("D"),
        ["customer"] = state.CustomerId,
        ["subscription"] = state.SubscriptionId,
        ["invoice"] = null,
        ["url"] = "https://checkout.stripe.test/c/pay/" + id,
        ["expires_at"] = created.AddHours(24).ToUnixTimeSeconds(),
        ["created"] = created.ToUnixTimeSeconds(),
        ["livemode"] = false,
        ["metadata"] = new JsonObject
        {
            ["orderId"] = state.OrderId.ToString("D"),
            ["tenantId"] = state.TenantId.ToString("D"),
            ["subscriptionId"] = state.CommerceSubscriptionId.ToString("D"),
        },
    }.ToJsonString(_json);

    private string? SubscriptionJson(string id)
    {
        lock (_sync)
        {
            if (!_bySubscription.TryGetValue(id, out var state))
            {
                return null;
            }

            var controls = Controls(state.OrderId);
            var renewal = controls.RenewalInvoiceId is { } renewalInvoiceId &&
                          _renewalInvoices.TryGetValue(renewalInvoiceId, out var renewalInvoice)
                ? renewalInvoice
                : null;
            var start = (controls.LineStart ?? renewal?.LineStart ?? Now).ToUnixTimeSeconds();
            var end = (controls.LineEnd ?? renewal?.LineEnd ?? state.PeriodEnd ?? Now.AddMonths(1)).ToUnixTimeSeconds();
            return new JsonObject
            {
                ["id"] = state.SubscriptionId,
                ["object"] = "subscription",
                ["status"] = "active",
                ["customer"] = state.CustomerId,
                ["current_period_start"] = start,
                ["current_period_end"] = end,
                ["latest_invoice"] = controls.RenewalInvoiceId ?? state.InvoiceId,
                ["currency"] = "usd",
                ["livemode"] = false,
                ["metadata"] = new JsonObject
                {
                    ["orderId"] = state.OrderId.ToString("D"),
                    ["tenantId"] = state.TenantId.ToString("D"),
                    ["subscriptionId"] = state.CommerceSubscriptionId.ToString("D"),
                },
                ["items"] = new JsonObject
                {
                    ["object"] = "list",
                    ["has_more"] = false,
                    ["data"] = SubscriptionItemsNode(state, start, end),
                },
            }.ToJsonString(_json);
        }
    }

    private string? InvoiceJson(string id)
    {
        lock (_sync)
        {
            if (!_byInvoice.TryGetValue(id, out var state))
            {
                return _renewalInvoices.TryGetValue(id, out var renewal)
                    ? RenewalInvoiceJson(renewal)
                    : null;
            }

            var controls = Controls(state.OrderId);
            var headerStart = (controls.HeaderStart ?? Now).ToUnixTimeSeconds();
            var headerEnd = (controls.HeaderEnd ?? state.PeriodEnd ?? Now.AddMonths(1)).ToUnixTimeSeconds();
            var lineStart = (controls.LineStart ?? controls.HeaderStart ?? Now).ToUnixTimeSeconds();
            var lineEnd = (controls.LineEnd ?? controls.HeaderEnd ?? state.PeriodEnd ?? Now.AddMonths(1)).ToUnixTimeSeconds();
            var invoice = new JsonObject
            {
                ["id"] = state.InvoiceId,
                ["object"] = "invoice",
                ["status"] = state.Paid ? "paid" : "open",
                ["paid"] = state.Paid,
                ["amount_paid"] = state.Paid ? state.AmountMinor : 0,
                ["amount_remaining"] = state.Paid ? 0 : state.AmountMinor,
                ["amount_due"] = state.Paid ? 0 : state.AmountMinor,
                ["currency"] = "usd",
                ["livemode"] = false,
                ["subscription"] = state.SubscriptionId,
                ["customer"] = state.CustomerId,
                ["period_start"] = headerStart,
                ["period_end"] = headerEnd,
                ["status_transitions"] = new JsonObject(),
                ["parent"] = new JsonObject
                {
                    ["type"] = "subscription_details",
                    ["subscription_details"] = new JsonObject
                    {
                        ["subscription"] = state.SubscriptionId,
                        ["metadata"] = new JsonObject
                        {
                            ["orderId"] = state.OrderId.ToString("D"),
                            ["tenantId"] = state.TenantId.ToString("D"),
                            ["subscriptionId"] = state.CommerceSubscriptionId.ToString("D"),
                        },
                    },
                },
                ["lines"] = InvoiceLinesNode(state, lineStart, lineEnd),
            };
            if (!controls.OmitInvoicePayments)
            {
                invoice["payments"] = InvoicePaymentsNode(state);
            }

            return invoice.ToJsonString(_json);
        }
    }

    private string? RenewalInvoiceJson(RenewalInvoice renewal)
    {
        var state = _byOrder.TryGetValue(renewal.OrderId.ToString("D"), out var candidate) ? candidate : null;
        return state is null ? null : RenewalInvoiceObject(renewal, state).ToJsonString(_json);
    }

    private static JsonObject RenewalInvoiceObject(RenewalInvoice renewal, ProviderState state)
    {
        return new JsonObject
        {
            ["id"] = renewal.InvoiceId,
            ["object"] = "invoice",
            ["status"] = renewal.Paid ? "paid" : "open",
            ["paid"] = renewal.Paid,
            ["billing_reason"] = "subscription_cycle",
            ["amount_paid"] = renewal.Paid ? state.AmountMinor : 0,
            ["amount_remaining"] = renewal.Paid ? 0 : state.AmountMinor,
            ["amount_due"] = renewal.Paid ? 0 : state.AmountMinor,
            ["currency"] = "usd",
            ["livemode"] = false,
            ["subscription"] = state.SubscriptionId,
            ["customer"] = state.CustomerId,
            ["period_start"] = renewal.HeaderStart.ToUnixTimeSeconds(),
            ["period_end"] = renewal.HeaderEnd.ToUnixTimeSeconds(),
            ["status_transitions"] = new JsonObject(),
            ["parent"] = new JsonObject
            {
                ["type"] = "subscription_details",
                ["subscription_details"] = new JsonObject
                {
                    ["subscription"] = state.SubscriptionId,
                    ["metadata"] = new JsonObject
                    {
                        ["orderId"] = state.OrderId.ToString("D"),
                        ["tenantId"] = state.TenantId.ToString("D"),
                        ["subscriptionId"] = state.CommerceSubscriptionId.ToString("D"),
                    },
                },
            },
            ["payments"] = new JsonObject
            {
                ["object"] = "list",
                ["has_more"] = false,
                ["data"] = new JsonArray(),
            },
            ["lines"] = InvoiceLinesNode(
                state,
                renewal.LineStart.ToUnixTimeSeconds(),
                renewal.LineEnd.ToUnixTimeSeconds()),
        };
    }

#pragma warning disable MA0051 // The fixture keeps query parsing, cursor semantics and JSON shaping in one ordered method.
    private string SessionListJson(IQueryCollection query)
    {
        var subscriptionId = query["subscription"].ToString();
        var startingAfter = query["starting_after"].ToString();
        var limit = int.TryParse(
            query["limit"].ToString(),
            NumberStyles.Integer,
            CultureInfo.InvariantCulture,
            out var requestedLimit) && requestedLimit > 0
            ? Math.Min(requestedLimit, 100)
            : 100;
        var createdGte = ParseUnixInstant(query["created[gte]"].ToString());
        var createdLte = ParseUnixInstant(query["created[lte]"].ToString());

        lock (_sync)
        {
            ProviderState? filteredState = null;
            if (!string.IsNullOrWhiteSpace(subscriptionId))
            {
                _ = _bySubscription.TryGetValue(subscriptionId, out filteredState);
            }

            List<(string Id, long Created, string Json)> entries = [];
            if (string.IsNullOrWhiteSpace(subscriptionId))
            {
                foreach (var state in _bySession.Values)
                {
                    entries.Add((
                        state.SessionId,
                        SessionCreatedAt(state).ToUnixTimeSeconds(),
                        SessionJson(state)));
                }

                foreach (var seeded in _seededSessions)
                {
                    entries.Add((seeded.Id, seeded.Created, seeded.Json));
                }
            }
            else if (filteredState is not null)
            {
                if (_bySession.ContainsKey(filteredState.SessionId))
                {
                    entries.Add((
                        filteredState.SessionId,
                        SessionCreatedAt(filteredState).ToUnixTimeSeconds(),
                        SessionJson(filteredState)));
                }

                foreach (var seeded in _seededSessions)
                {
                    if (string.Equals(seeded.SubscriptionId, subscriptionId, StringComparison.Ordinal))
                    {
                        entries.Add((seeded.Id, seeded.Created, seeded.Json));
                    }
                }
            }

            var ordered = entries
                .Where(entry => (createdGte is null || entry.Created >= createdGte) &&
                                (createdLte is null || entry.Created <= createdLte))
                .OrderByDescending(static entry => entry.Created)
                .ThenByDescending(static entry => entry.Id, StringComparer.Ordinal)
                .ToList();

            var cursorIndex = string.IsNullOrWhiteSpace(startingAfter)
                ? -1
                : ordered.FindIndex(entry => string.Equals(entry.Id, startingAfter, StringComparison.Ordinal));
            var startIndex = cursorIndex >= 0 ? cursorIndex + 1 : 0;
            if (cursorIndex >= 0)
            {
                if (string.IsNullOrWhiteSpace(subscriptionId))
                {
                    _sessionScanStartingAfterRequests.Add(startingAfter);
                }
                else
                {
                    _filteredSessionScanStartingAfterRequests.Add(startingAfter);
                }
            }

            List<(string Id, long Created, string Json)> page;
            bool hasMore;
            if (cursorIndex >= 0 && _stalledSessionScanCursors.Contains(startingAfter))
            {
                // Replay the window ending at the requested cursor so the last
                // identifier equals starting_after and the scan cannot advance.
                var pageStart = Math.Max(0, cursorIndex - limit + 1);
                page = [.. ordered.Skip(pageStart).Take(cursorIndex - pageStart + 1)];
                hasMore = true;
                _ = _stalledSessionScanServes.TryGetValue(startingAfter, out var served);
                _stalledSessionScanServes[startingAfter] = served + 1;
            }
            else
            {
                page = [.. ordered.Skip(startIndex).Take(limit)];
                hasMore = startIndex + page.Count < ordered.Count;
            }

            var data = new JsonArray();
            foreach (var (_, _, json) in page)
            {
                data.Add(JsonNode.Parse(json));
            }

            return new JsonObject
            {
                ["object"] = "list",
                ["has_more"] = hasMore,
                ["url"] = "/v1/checkout/sessions",
                ["data"] = data,
            }.ToJsonString(_json);
        }
    }
#pragma warning restore MA0051

    private static long? ParseUnixInstant(string? value) =>
        string.IsNullOrWhiteSpace(value)
            ? null
            : ParseUnixSeconds(value) ?? ParseUnixInstantValue(value);

    private static long? ParseUnixSeconds(string value) =>
        long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds)
            ? seconds
            : null;

    private static long? ParseUnixInstantValue(string value) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var instant)
            ? instant.ToUnixTimeSeconds()
            : null;

    private DateTimeOffset SessionCreatedAt(ProviderState state) =>
        Controls(state.OrderId).SessionCreatedAt ?? state.CreatedAt;

    private string SubscriptionSearchJson(string query, string pageValue, string limitValue)
    {
        lock (_sync)
        {
            var orderKey = _byOrder.Keys.FirstOrDefault(key => query.Contains(key, StringComparison.Ordinal));
            var hidden = orderKey is not null && Controls(_byOrder[orderKey].OrderId).HideSubscriptionSearch;
            var ordered = orderKey is not null && !hidden
                ? BuildSearchResults(orderKey)
                : [];
            var page = string.IsNullOrWhiteSpace(pageValue) ? null : pageValue;
            _subscriptionSearchPages.Add(page ?? string.Empty);
            var limit = QueryLimit(limitValue);
            var start = ParseSearchPage(page, ordered.Count);
            var data = new JsonArray();
            for (var index = start; index < ordered.Count && data.Count < limit; index++)
            {
                data.Add(JsonNode.Parse(ordered[index]));
            }

            var hasMore = start + data.Count < ordered.Count;
            return new JsonObject
            {
                ["object"] = "search_result",
                ["url"] = "/v1/subscriptions/search",
                ["has_more"] = hasMore,
                ["next_page"] = hasMore ? (start + data.Count).ToString(CultureInfo.InvariantCulture) : null,
                ["data"] = data,
            }.ToJsonString(_json);
        }
    }

    private List<string> BuildSearchResults(string orderKey)
    {
        var state = _byOrder[orderKey];
        var results = new List<string>();
        results.AddRange(_seededSubscriptions
            .Where(candidate => string.Equals(candidate.OrderKey, orderKey, StringComparison.Ordinal))
            .Select(static candidate => candidate.Json));
        if (SubscriptionJson(state.SubscriptionId) is { } subscription)
        {
            results.Add(subscription);
        }

        return results;
    }

    private static int QueryLimit(string value) =>
        int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var limit) && limit > 0
            ? Math.Min(limit, 100)
            : 10;

    private static int ParseSearchPage(string? page, int count) =>
        page is not null &&
        int.TryParse(page, NumberStyles.Integer, CultureInfo.InvariantCulture, out var start) &&
        start >= 0 &&
        start <= count
            ? start
            : 0;

    private string? ChargeJson(string id)
    {
        lock (_sync)
        {
            return _byOrder.Values.FirstOrDefault(candidate => string.Equals(id, ChargeId(candidate), StringComparison.Ordinal)) is { } state
                ? ChargeJson(id, state)
                : null;
        }
    }

    private string ChargeJson(string id, ProviderState state) => new JsonObject
    {
        ["id"] = id,
        ["object"] = "charge",
        ["livemode"] = false,
        ["paid"] = state.Paid,
        ["currency"] = "usd",
        ["amount"] = state.AmountMinor,
        ["amount_refunded"] = state.Refunded ? state.AmountMinor : 0,
        ["refunded"] = state.Refunded,
        ["disputed"] = state.Disputed,
        ["payment_intent"] = PaymentIntentId(state),
        ["metadata"] = new JsonObject { ["orderId"] = state.OrderId.ToString("D") },
    }.ToJsonString(_json);

    private string? PaymentIntentJson(string id)
    {
        lock (_sync)
        {
            var state = _byOrder.Values.FirstOrDefault(candidate => string.Equals(id, PaymentIntentId(candidate), StringComparison.Ordinal));
            if (state is null)
            {
                return null;
            }

            var key = state.OrderId.ToString("D");
            _paymentIntentReads[key] = _paymentIntentReads.TryGetValue(key, out var reads) ? reads + 1 : 1;
            return new JsonObject
            {
                ["id"] = id,
                ["object"] = "payment_intent",
                ["amount"] = state.AmountMinor,
                ["amount_received"] = state.Paid ? state.AmountMinor : 0,
                ["currency"] = "usd",
                ["livemode"] = false,
                ["status"] = state.Paid ? "succeeded" : "requires_payment_method",
                ["latest_charge"] = state.Paid ? ChargeId(state) : null,
                ["customer"] = state.CustomerId,
                ["metadata"] = new JsonObject { ["orderId"] = state.OrderId.ToString("D") },
            }.ToJsonString(_json);
        }
    }

    private string RefundJson(ProviderState state) => new JsonObject
    {
        ["id"] = "re_" + ChargeId(state),
        ["object"] = "refund",
        ["status"] = "succeeded",
        ["charge"] = ChargeId(state),
        ["payment_intent"] = PaymentIntentId(state),
        ["amount"] = state.Refunded ? state.AmountMinor : 0,
        ["currency"] = "usd",
        ["livemode"] = false,
        ["metadata"] = new JsonObject { ["orderId"] = state.OrderId.ToString("D") },
    }.ToJsonString(_json);

    private string DisputeJson(ProviderState state) => new JsonObject
    {
        ["id"] = "dp_" + state.OrderId.ToString("N"),
        ["object"] = "dispute",
        ["status"] = state.DisputeStatus ?? "needs_response",
        ["charge"] = ChargeId(state),
        ["payment_intent"] = PaymentIntentId(state),
        ["currency"] = "usd",
        ["amount"] = state.AmountMinor,
        ["created"] = Now.ToUnixTimeSeconds(),
        ["livemode"] = false,
        ["metadata"] = new JsonObject { ["orderId"] = state.OrderId.ToString("D") },
    }.ToJsonString(_json);

    private string DisputeListJson(string chargeId)
    {
        lock (_sync)
        {
            var state = _byOrder.Values.FirstOrDefault(candidate => string.Equals(chargeId, ChargeId(candidate), StringComparison.Ordinal));
            var data = state is { Disputed: true }
                ? new JsonArray(new JsonObject
                {
                    ["id"] = "dp_" + state.OrderId.ToString("N"),
                    ["object"] = "dispute",
                    ["status"] = state.DisputeStatus ?? "needs_response",
                    ["charge"] = chargeId,
                    ["payment_intent"] = PaymentIntentId(state),
                    ["currency"] = "usd",
                    ["amount"] = state.AmountMinor,
                    ["created"] = Now.ToUnixTimeSeconds(),
                    ["livemode"] = false,
                    ["metadata"] = new JsonObject { ["orderId"] = state.OrderId.ToString("D") },
                })
                : [];
            return new JsonObject
            {
                ["object"] = "list",
                ["has_more"] = false,
                ["url"] = "/v1/disputes",
                ["data"] = data,
            }.ToJsonString(_json);
        }
    }

    private string InvoiceListJson(string subscriptionId)
    {
        lock (_sync)
        {
            var data = _bySubscription.TryGetValue(subscriptionId, out var state) && InvoiceJson(state.InvoiceId) is { } invoice
                ? new JsonArray(JsonNode.Parse(invoice))
                : [];
            return new JsonObject
            {
                ["object"] = "list",
                ["has_more"] = false,
                ["url"] = "/v1/invoices",
                ["data"] = data,
            }.ToJsonString(_json);
        }
    }

    private string InvoicePaymentsListJson(string invoiceId, string startingAfter)
    {
        lock (_sync)
        {
            var data = new JsonArray();
            var hasMore = false;
            if (_byInvoice.TryGetValue(invoiceId, out var state))
            {
                if (Controls(state.OrderId).SplitInvoicePayments && string.IsNullOrWhiteSpace(startingAfter))
                {
                    data.Add(OpenInvoicePaymentNode(state));
                    hasMore = true;
                }
                else
                {
                    data.Add(InvoicePaymentNode(state));
                }
            }

            return new JsonObject
            {
                ["object"] = "list",
                ["url"] = "/v1/invoice_payments",
                ["has_more"] = hasMore,
                ["data"] = data,
            }.ToJsonString(_json);
        }
    }

    private string RefundListJson(string chargeId)
    {
        lock (_sync)
        {
            var refunded = _byOrder.Values.Any(state => state.Refunded && state.InvoiceId.Contains(chargeId, StringComparison.Ordinal));
            var data = refunded
                ? new JsonArray(new JsonObject
                {
                    ["id"] = "re_" + chargeId,
                    ["object"] = "refund",
                    ["status"] = "succeeded",
                    ["charge"] = chargeId,
                    ["amount"] = 1000,
                    ["currency"] = "usd",
                })
                : [];
            return new JsonObject
            {
                ["object"] = "list",
                ["has_more"] = false,
                ["url"] = "/v1/refunds",
                ["data"] = data,
            }.ToJsonString(_json);
        }
    }

    private string? PriceJson(string id) =>
        Amount(id) is 0 ? null : PriceNode(id).ToJsonString(_json);

    private static string ChargeId(ProviderState state) => "ch_" + state.OrderId.ToString("N");

    private static string PaymentIntentId(ProviderState state) => "pi_" + state.OrderId.ToString("N");
#pragma warning restore SA1204

    private OrderControls Controls(Guid orderId) =>
        _controls.TryGetValue(orderId.ToString("D"), out var controls) ? controls : DefaultControls;

    private void UpdateControls(Guid orderId, Func<OrderControls, OrderControls> update)
    {
        var key = orderId.ToString("D");
        _controls[key] = update(_controls.TryGetValue(key, out var controls) ? controls : DefaultControls);
    }

    private readonly record struct SessionCreateFailure(int StatusCode, bool? ShouldRetry);

    private sealed record OrderControls(
        bool PaymentIntentBacked,
        DateTimeOffset? HeaderStart,
        DateTimeOffset? HeaderEnd,
        DateTimeOffset? LineStart,
        DateTimeOffset? LineEnd,
        string? RenewalInvoiceId,
        DateTimeOffset? SessionExpiresAt,
        DateTimeOffset? SessionCreatedAt,
        bool OmitInvoicePayments,
        bool SplitInvoicePayments,
        bool HideSubscriptionSearch,
        long? InvoicePaymentAmountMinor);

    private sealed record SeededSession(string OrderKey, string Id, long Created, string Json, string? SubscriptionId);

    private sealed record SeededSubscription(string OrderKey, string Json);

    private sealed record RenewalInvoice(
        Guid OrderId,
        string InvoiceId,
        DateTimeOffset HeaderStart,
        DateTimeOffset HeaderEnd,
        DateTimeOffset LineStart,
        DateTimeOffset LineEnd,
        bool Paid = false);
}
