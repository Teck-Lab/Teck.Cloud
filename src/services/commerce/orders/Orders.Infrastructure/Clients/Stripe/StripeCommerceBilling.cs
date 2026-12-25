using System.Net;
using Stripe;
using Stripe.Checkout;
using Teck.Cloud.Commerce.Orders.Application.Orders.Ports;
using Teck.Cloud.Commerce.Orders.Domain.Aggregates.Orders;

namespace Teck.Cloud.Commerce.Orders.Infrastructure.Clients.Stripe;

/// <summary>
/// Stripe Billing adapter. Notifications are triggers only; every payment fact comes from a
/// server-side re-fetch that verifies the stored order, session, subscription and invoice binding.
/// </summary>
internal sealed class StripeCommerceBilling : ICommerceBilling
{
    private const string MetadataOrderId = "orderId";
    private const string MetadataTenantId = "tenantId";
    private const string MetadataSubscriptionId = "subscriptionId";
    private const string MetadataCatalogKey = "catalogKey";
    private const string SubscriptionMode = "subscription";
    private const string MonthlyInterval = "month";

    private const string SearchCursorPrefix = "search:";

    private const string FilteredCursorPrefix = "filtered:";

    private const string WindowCursorPrefix = "window:";

    private const int DiscoveryPageSize = 10;

    private const int MaxDiscoveryPagesPerAttempt = 10;

    /// <summary>
    /// The worker switches from create to lookup-only recovery at the same fixed
    /// retention boundary, so a restart can never issue a create after the
    /// provider stopped guaranteeing same-key replay.
    /// </summary>
    private static readonly TimeSpan IdempotencyRetention =
        TimeSpan.FromHours(Order.DefaultCheckoutAmbiguityHours);

    private static readonly TimeSpan RecoveryVisibilityGrace = TimeSpan.FromHours(1);

    private static readonly HashSet<string> ActiveDisputeStatuses =
    [
        with(StringComparer.Ordinal),
        "warning_needs_response",
        "warning_under_review",
        "needs_response",
        "under_review",
    ];

    private readonly StripeCommerceOptions _options;

    private readonly TimeProvider _timeProvider;

    private readonly BillingProviderMode? _mode;

    private readonly string? _accountId;

    private readonly string? _checkoutOrigin;

    private readonly string? _successUrlTemplate;

    private readonly string? _cancelUrlTemplate;

    private readonly string? _configurationFailure;

    private readonly string? _checkoutConfigurationFailure;

    private readonly PriceService? _prices;

    private readonly SessionService? _sessions;

    private readonly SessionService? _sessionCreates;

    private readonly SessionLineItemService? _sessionLineItems;

    private readonly SubscriptionService? _subscriptions;

    private readonly InvoiceService? _invoices;

    private readonly InvoicePaymentService? _invoicePayments;

    private readonly PaymentIntentService? _paymentIntents;

    private readonly ChargeService? _charges;

    private readonly DisputeService? _disputes;

    private readonly AccountService? _accounts;

    internal StripeCommerceBilling(StripeCommerceOptions options, TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(timeProvider);

        _options = options;
        _timeProvider = timeProvider;
        _mode = TryParseMode(options.Mode, out var mode) ? mode : null;
        _accountId = NormalizeOptional(options.AccountId);
        _checkoutOrigin = NormalizeOrigin(options.CheckoutOrigin);
        _successUrlTemplate = NormalizeReturnUrlTemplate(options.SuccessUrl);
        _cancelUrlTemplate = NormalizeReturnUrlTemplate(options.CancelUrl);

        var settings = ReadClientSettings(options, out var clientFailure);
        _configurationFailure = clientFailure;
        if (settings is not null)
        {
            var client = new StripeClient(settings.ApiKey, apiBase: settings.ApiBase);

            // Every create send rechecks the durable deadline before it is issued.
            // The SDK's hidden network retries would replay a transient failure
            // past that check, so creates use a client without automatic retries
            // and the adapter's single explicit retry remains the only replay.
            var createClient = new StripeClient(
                settings.ApiKey,
                httpClient: new SystemNetHttpClient(maxNetworkRetries: 0),
                apiBase: settings.ApiBase);
            _prices = new PriceService(client);
            _sessions = new SessionService(client);
            _sessionCreates = new SessionService(createClient);
            _sessionLineItems = new SessionLineItemService(client);
            _subscriptions = new SubscriptionService(client);
            _invoices = new InvoiceService(client);
            _invoicePayments = new InvoicePaymentService(client);
            _paymentIntents = new PaymentIntentService(client);
            _charges = new ChargeService(client);
            _disputes = new DisputeService(client);
            _accounts = new AccountService(client);
        }

        _checkoutConfigurationFailure =
            _checkoutOrigin is null || _successUrlTemplate is null || _cancelUrlTemplate is null
                ? BillingFailureCodes.InvalidConfiguration
                : null;
    }

    /// <inheritdoc/>
    public async Task<BillingPriceVerification> ValidatePriceAsync(
        BillingPrice price,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(price);

        if (!TryResolveExpectedLines(price, out var expectedLines, out var expectedCurrency))
        {
            return PriceFailure(BillingFailureCodes.InvalidConfiguration);
        }

        if (_mode is not { } mode || _configurationFailure is not null || _prices is null)
        {
            return PriceFailure(BillingFailureCodes.InvalidConfiguration);
        }

        try
        {
            var account = await VerifyAccountAsync(cancellationToken).ConfigureAwait(false);
            return account.FailureCode is { } accountFailure
                ? PriceFailure(accountFailure)
                : await VerifyPricesAsync(expectedLines, expectedCurrency, mode, cancellationToken)
                    .ConfigureAwait(false);
        }
        catch (StripeException ex)
        {
            return PriceFailure(ex.HttpStatusCode == HttpStatusCode.NotFound
                ? BillingFailureCodes.InvalidConfiguration
                : MapProviderFailure(ex));
        }
        catch (HttpRequestException)
        {
            return PriceFailure(BillingFailureCodes.ProviderUnavailable);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return PriceFailure(BillingFailureCodes.ProviderUnavailable);
        }
    }

    /// <inheritdoc/>
    public Task<BillingCheckout> CreateAsync(BillingOrder order, CancellationToken cancellationToken)
        => CreateOrRecoverAsync(order, allowCreate: true, cancellationToken);

    /// <inheritdoc/>
    public Task<BillingCheckout> RecoverAsync(BillingOrder order, CancellationToken cancellationToken)
        => CreateOrRecoverAsync(order, allowCreate: false, cancellationToken);

    /// <inheritdoc/>
    public async Task<BillingReconciliation> ReconcileAsync(
        BillingOrder order,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(order);

        var now = _timeProvider.GetUtcNow();
        var state = CreateState(order, now);
        if (state is null)
        {
            return Reconciliation(now, BillingEvidenceStatus.Unavailable, _mode ?? BillingProviderMode.Test, BillingFailureCodes.InvalidConfiguration);
        }

        if (order.CheckoutSessionId is null && order.ProviderSubscriptionId is null)
        {
            return Reconciliation(now, BillingEvidenceStatus.None, state.Mode, failureCode: null);
        }

        // Evidence is only authoritative for the account the server key actually
        // authenticates as. A configured/effective account mismatch must fail
        // closed before any provider object is read as this order's evidence.
        var account = await VerifyAccountAsync(cancellationToken).ConfigureAwait(false);
        if (account.FailureCode is { } accountFailure)
        {
            // An unverified effective identity cannot be stamped as evidence.
            return new BillingReconciliation(
                BillingEvidenceStatus.Unavailable,
                state.Mode,
                AccountId: null,
                ProviderSessionId: null,
                ProviderSubscriptionId: null,
                InvoiceId: null,
                ChargeId: null,
                PaymentIntentId: null,
                PaidPeriodStart: null,
                PaidPeriodEnd: null,
                AmountPaidMinor: null,
                Currency: null,
                VerifiedAtUtc: now,
                FailureCode: accountFailure);
        }

        var failure = await LoadSessionAsync(state, cancellationToken).ConfigureAwait(false);
        if (failure is not null)
        {
            return failure;
        }

        if (string.IsNullOrWhiteSpace(state.SubscriptionId))
        {
            return Reconciliation(now, BillingEvidenceStatus.Pending, state.Mode, failureCode: null, sessionId: state.SessionId);
        }

        failure = await LoadSubscriptionAsync(state, cancellationToken).ConfigureAwait(false);
        if (failure is not null)
        {
            return failure;
        }

        failure = await LoadInvoiceAsync(state, cancellationToken).ConfigureAwait(false);
        return failure
            ?? await LoadFundingAsync(state, cancellationToken).ConfigureAwait(false)
            ?? await EvaluateAsync(state, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public BillingNotice? ParseWebhook(string rawBody, string signatureHeader)
    {
        var providerEvent = VerifyWebhookEvent(rawBody, signatureHeader);
        return providerEvent is null ? null : MapNotice(providerEvent);
    }

    private static bool TryParseMode(string? value, out BillingProviderMode mode)
    {
        var normalized = NormalizeOptional(value);
        mode = BillingProviderMode.Test;
        if (string.Equals(normalized, "test", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (string.Equals(normalized, "live", StringComparison.OrdinalIgnoreCase))
        {
            mode = BillingProviderMode.Live;
            return true;
        }

        return false;
    }

    private static bool IsLive(BillingProviderMode mode) => mode == BillingProviderMode.Live;

    private static string? NormalizeOptional(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string? NormalizeCurrency(string? value)
    {
        var normalized = NormalizeOptional(value);
        return normalized is null || normalized.Length != 3 ? null : normalized.ToUpperInvariant();
    }

    private static DateTimeOffset AsUtc(DateTime value) => new(DateTime.SpecifyKind(value, DateTimeKind.Utc));

    private static bool TryExpectedPriceCurrency(IReadOnlyList<BillingPriceLine> lines, out string currency)
    {
        currency = string.Empty;
        var expected = lines is { Count: > 0 } ? NormalizeCurrency(lines[0].Currency) : null;
        if (expected is null || !lines.All(line =>
                !string.IsNullOrWhiteSpace(line.Code) &&
                line.UnitAmountMinor > 0 &&
                string.Equals(line.Interval, MonthlyInterval, StringComparison.OrdinalIgnoreCase) &&
                line.IntervalCount == 1 &&
                string.Equals(NormalizeCurrency(line.Currency), expected, StringComparison.Ordinal)))
        {
            return false;
        }

        currency = expected;
        return true;
    }

    private static bool TryExpectedCurrency(IReadOnlyList<BillingVerifiedPriceLine> lines, out string currency)
    {
        currency = string.Empty;
        var expected = lines is { Count: > 0 } ? NormalizeCurrency(lines[0].Currency) : null;
        if (expected is null || !lines.All(line =>
                !string.IsNullOrWhiteSpace(line.ProviderPriceId) &&
                string.Equals(NormalizeCurrency(line.Currency), expected, StringComparison.Ordinal)))
        {
            return false;
        }

        currency = expected;
        return true;
    }

    private static bool TryExpectedTotal(IReadOnlyList<BillingVerifiedPriceLine> lines, out long total)
    {
        total = 0;
        if (lines is not { Count: > 0 } || !lines.All(static line => line.UnitAmountMinor > 0))
        {
            return false;
        }

        try
        {
            total = lines.Sum(static line => line.UnitAmountMinor);
            return true;
        }
        catch (OverflowException)
        {
            return false;
        }
    }

    private static bool IsExpectedPrice(
        Price price,
        BillingPriceLine line,
        string providerPriceId,
        string expectedCurrency,
        BillingProviderMode mode)
        => string.Equals(price.Id, providerPriceId, StringComparison.Ordinal) &&
           price.Livemode == IsLive(mode) &&
           price.Active &&
           price.Deleted != true &&
           string.Equals(price.Type, "recurring", StringComparison.Ordinal) &&
           price.Recurring is not null &&
           string.Equals(price.Recurring.Interval, MonthlyInterval, StringComparison.Ordinal) &&
           price.Recurring.IntervalCount == line.IntervalCount &&
           price.UnitAmount is long unitAmount &&
           unitAmount == line.UnitAmountMinor &&
           string.Equals(NormalizeCurrency(price.Currency), expectedCurrency, StringComparison.Ordinal);

    private static bool MetadataMatches(Dictionary<string, string>? metadata, BillingOrder order)
        => metadata is not null &&
           metadata.TryGetValue(MetadataOrderId, out var orderId) &&
           metadata.TryGetValue(MetadataTenantId, out var tenantId) &&
           metadata.TryGetValue(MetadataSubscriptionId, out var subscriptionId) &&
           string.Equals(orderId, order.OrderId.ToString("D"), StringComparison.Ordinal) &&
           string.Equals(tenantId, order.TenantId.ToString("D"), StringComparison.Ordinal) &&
           string.Equals(subscriptionId, order.SubscriptionId.ToString("D"), StringComparison.Ordinal);

    private static bool IsTerminalUnpaidSession(Session session, DateTimeOffset now)
        => string.Equals(session.Status, "expired", StringComparison.Ordinal) ||
           (string.Equals(session.Status, "open", StringComparison.Ordinal) &&
            session.ExpiresAt != default &&
            AsUtc(session.ExpiresAt) <= now);

    private static bool IsSettledInvoice(Invoice invoice)
        => string.Equals(invoice.Status, "paid", StringComparison.Ordinal) &&
           invoice.AmountRemaining == 0 &&
           invoice.AmountPaid > 0;

    private static bool IsTerminalInvoice(Invoice invoice)
        => string.Equals(invoice.Status, "void", StringComparison.Ordinal) ||
           string.Equals(invoice.Status, "uncollectible", StringComparison.Ordinal);

    private static BillingEvidenceStatus UnsettledInvoiceStatus(Invoice invoice)
        => IsTerminalInvoice(invoice) ? BillingEvidenceStatus.Canceled : BillingEvidenceStatus.Pending;

    private static string? TryResolveInvoicePeriod(
        Invoice invoice,
        BillingOrder order,
        string subscriptionId,
        string currency,
        out DateTimeOffset periodStart,
        out DateTimeOffset periodEnd)
    {
        periodStart = default;
        periodEnd = default;
        var linesFailure = TryGetInvoiceLines(invoice, out var lines);
        if (linesFailure is not null)
        {
            return linesFailure;
        }

        DateTimeOffset? sharedStart = null;
        DateTimeOffset? sharedEnd = null;
        foreach (var orderLine in order.Lines)
        {
            var failure = TryResolveLinePeriod(
                lines,
                orderLine,
                subscriptionId,
                currency,
                out var lineStart,
                out var lineEnd);
            if (failure is not null)
            {
                return failure;
            }

            if (sharedStart is { } expectedStart &&
                (expectedStart != lineStart || sharedEnd != lineEnd))
            {
                return BillingFailureCodes.BindingMismatch;
            }

            sharedStart = lineStart;
            sharedEnd = lineEnd;
        }

        periodStart = sharedStart.GetValueOrDefault();
        periodEnd = sharedEnd.GetValueOrDefault();
        return periodStart < periodEnd ? null : BillingFailureCodes.BindingMismatch;
    }

    private static string? VerifyInvoiceBinding(ReconcileState state, Invoice invoice)
    {
        var bindingMismatch = invoice.Livemode != IsLive(state.Mode) ||
            (invoice.Parent?.SubscriptionDetails?.SubscriptionId is string invoiceSubscriptionId &&
             !string.Equals(invoiceSubscriptionId, state.SubscriptionId, StringComparison.Ordinal));
        var currencyMatches = string.Equals(
            NormalizeCurrency(invoice.Currency),
            state.Currency,
            StringComparison.Ordinal);
        return (bindingMismatch, currencyMatches) switch
        {
            (true, _) => BillingFailureCodes.BindingMismatch,
            (false, true) => null,
            (false, false) => BillingFailureCodes.CurrencyMismatch,
        };
    }

    private static string? TryGetInvoiceLines(Invoice invoice, out List<InvoiceLineItem> lines)
    {
        lines = [];
        var invoiceLines = invoice.Lines;
        if (invoiceLines is null)
        {
            return BillingFailureCodes.PriceMismatch;
        }

        if (invoiceLines.HasMore)
        {
            return BillingFailureCodes.PriceMismatch;
        }

        var data = invoiceLines.Data;
        if (data is null)
        {
            return BillingFailureCodes.PriceMismatch;
        }

        if (data.Count == 0)
        {
            return BillingFailureCodes.PriceMismatch;
        }

        lines = data;
        return null;
    }

    private static string? TryResolveLinePeriod(
        List<InvoiceLineItem> lines,
        BillingVerifiedPriceLine orderLine,
        string subscriptionId,
        string currency,
        out DateTimeOffset lineStart,
        out DateTimeOffset lineEnd)
    {
        lineStart = default;
        lineEnd = default;
        var failure = TryFindMatchingLine(lines, orderLine, out var match);
        if (failure is not null)
        {
            return failure;
        }

        var line = match!;
        if (!string.Equals(NormalizeCurrency(line.Currency), currency, StringComparison.Ordinal))
        {
            return BillingFailureCodes.CurrencyMismatch;
        }

        var details = line.Parent?.SubscriptionItemDetails;
        if (details is null)
        {
            return BillingFailureCodes.BindingMismatch;
        }

        if (line.Period is not { } period ||
            details.Proration ||
            !string.Equals(details.Subscription, subscriptionId, StringComparison.Ordinal))
        {
            return BillingFailureCodes.BindingMismatch;
        }

        lineStart = AsUtc(period.Start);
        lineEnd = AsUtc(period.End);
        return lineStart > DateTimeOffset.UnixEpoch && lineEnd > lineStart
            ? null
            : BillingFailureCodes.BindingMismatch;
    }

    private static string? TryFindMatchingLine(
        List<InvoiceLineItem> lines,
        BillingVerifiedPriceLine orderLine,
        out InvoiceLineItem? match)
    {
        match = null;
        var matchCount = 0;
        var amountMismatch = false;
        foreach (var candidate in lines)
        {
            if (!string.Equals(
                    candidate.Pricing?.PriceDetails?.PriceId,
                    orderLine.ProviderPriceId,
                    StringComparison.Ordinal) ||
                candidate.Quantity != 1)
            {
                continue;
            }

            if (candidate.Amount != orderLine.UnitAmountMinor)
            {
                amountMismatch = true;
                continue;
            }

            match = candidate;
            matchCount++;
        }

        return matchCount switch
        {
            0 when amountMismatch => BillingFailureCodes.AmountMismatch,
            0 => BillingFailureCodes.PriceMismatch,
            1 => null,
            _ => BillingFailureCodes.PriceMismatch,
        };
    }

    private static string? VerifyPaymentIntent(PaymentIntent paymentIntent, Invoice invoice, ReconcileState state)
    {
        return (paymentIntent.Livemode == IsLive(state.Mode) &&
            string.Equals(paymentIntent.Status, "succeeded", StringComparison.Ordinal),
            string.Equals(NormalizeCurrency(paymentIntent.Currency), state.Currency, StringComparison.Ordinal),
            paymentIntent.Amount == invoice.AmountPaid) switch
        {
            (false, _, _) => BillingFailureCodes.BindingMismatch,
            (true, false, _) => BillingFailureCodes.CurrencyMismatch,
            (true, true, false) => BillingFailureCodes.AmountMismatch,
            _ => null,
        };
    }

    private static Guid? ParseOrderId(Dictionary<string, string>? metadata)
        => metadata is not null && metadata.TryGetValue(MetadataOrderId, out var value)
            ? ParseOrderIdFromText(value)
            : null;

    private static Guid? ParseOrderIdFromText(string? value)
        => Guid.TryParse(value, out var orderId) ? orderId : null;

    private static bool IsAmbiguous(StripeException exception)
        => (int)exception.HttpStatusCode >= 500
            || exception.HttpStatusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests;

    private static bool TryReadRetryGuidance(StripeException exception, out bool shouldRetry)
    {
        // Stripe answers an explicit retry veto with a false header. When the
        // header is absent the SDK's own policy applies: retry ambiguity and
        // conflicts inside the same-key retention window.
        shouldRetry = false;
        var headers = exception.StripeResponse?.Headers;
        return headers is not null
            && headers.TryGetValues("Stripe-Should-Retry", out var values)
            && bool.TryParse(values.FirstOrDefault(), out shouldRetry);
    }

    private static bool ShouldRetryCreate(StripeException exception)
        => TryReadRetryGuidance(exception, out var shouldRetry)
            ? shouldRetry
            : IsAmbiguous(exception) || exception.HttpStatusCode == HttpStatusCode.Conflict;

    private static bool IsReplayForbidden(StripeException exception)
        => TryReadRetryGuidance(exception, out var shouldRetry) && !shouldRetry;

    private static DisputeEvidence ClassifyDisputes(List<Dispute> data)
    {
        var active = false;
        var lost = false;
        foreach (var dispute in data)
        {
            var status = NormalizeOptional(dispute.Status) ?? string.Empty;
            if (ActiveDisputeStatuses.Contains(status))
            {
                active = true;
            }
            else if (string.Equals(status, "lost", StringComparison.Ordinal) ||
                     string.Equals(status, "charge_refunded", StringComparison.Ordinal))
            {
                lost = true;
            }
            else if (!string.Equals(status, "won", StringComparison.Ordinal) &&
                     !string.Equals(status, "warning_closed", StringComparison.Ordinal) &&
                     !string.Equals(status, "prevented", StringComparison.Ordinal))
            {
                return DisputeEvidence.Unknown;
            }
        }

        return (lost, active, data.Count == 0) switch
        {
            (true, _, _) => DisputeEvidence.Lost,
            (_, true, _) => DisputeEvidence.Active,
            (_, _, true) => DisputeEvidence.Unknown,
            _ => DisputeEvidence.Resolved,
        };
    }

    private static string MapProviderFailure(StripeException exception)
    {
        if (string.Equals(exception.StripeError?.Code, "idempotency_key_in_use", StringComparison.Ordinal))
        {
            return BillingFailureCodes.IdempotencyConflict;
        }

        var transient = IsAmbiguous(exception) ||
                        exception.HttpStatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden;
        return transient ? BillingFailureCodes.ProviderUnavailable : BillingFailureCodes.ProviderRejected;
    }

    private static bool CanSendCreate(DateTimeOffset now, DateTimeOffset deadline)
        => now + BillingFailureCodes.CreateSafetyMargin <= deadline;

    private static bool CanDispatch(DateTimeOffset now, DateTimeOffset? deadline)
        => deadline is not { } absolute || now < absolute;

    private static string BuildIdempotencyKey(Guid orderId)
        => $"teck-cloud-commerce-checkout-v1-{orderId:N}";

    private static bool KeyMatchesMode(string apiKey, BillingProviderMode mode)
    {
        var liveKey = apiKey.StartsWith("sk_live_", StringComparison.Ordinal) ||
                      apiKey.StartsWith("rk_live_", StringComparison.Ordinal);
        var testKey = apiKey.StartsWith("sk_test_", StringComparison.Ordinal) ||
                      apiKey.StartsWith("rk_test_", StringComparison.Ordinal);
        return liveKey ? mode == BillingProviderMode.Live : !testKey || mode == BillingProviderMode.Test;
    }

    private static bool TryNormalizeApiBase(string? value, BillingProviderMode mode, out string apiBase)
    {
        apiBase = StripeCommerceOptions.DefaultApiBase;
        if (string.IsNullOrWhiteSpace(value))
        {
            return true;
        }

        if (!Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri) ||
            !string.IsNullOrEmpty(uri.UserInfo) ||
            !string.IsNullOrEmpty(uri.Query) ||
            !string.IsNullOrEmpty(uri.Fragment) ||
            uri.AbsolutePath.TrimEnd('/').Length != 0)
        {
            return false;
        }

        var secure = string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal);
        var testLoopback = mode == BillingProviderMode.Test &&
                           string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.Ordinal) &&
                           uri.IsLoopback;
        if (!secure && !testLoopback)
        {
            return false;
        }

        apiBase = uri.GetLeftPart(UriPartial.Authority);
        return true;
    }

    private static string? NormalizeOrigin(string? value)
    {
        var candidate = string.IsNullOrWhiteSpace(value)
            ? StripeCommerceOptions.DefaultCheckoutOrigin
            : value.Trim();
        return Uri.TryCreate(candidate, UriKind.Absolute, out var uri) &&
               IsAllowedOrigin(uri)
            ? uri.GetLeftPart(UriPartial.Authority)
            : null;
    }

    private static string? NormalizeReturnUrlTemplate(string? value)
    {
        var candidate = NormalizeOptional(value);
        return candidate is not null && IsHttpsUrl(ExpandReturnUrl(candidate, Guid.Empty))
            ? candidate
            : null;
    }

    private static string ExpandReturnUrl(string template, Guid orderId)
        => template.Replace("{orderId}", orderId.ToString("D"), StringComparison.Ordinal);

    private static bool IsAllowedCheckoutUrl(string url, string checkoutOrigin)
        => Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
           IsHttpsUrl(url) &&
           string.Equals(uri.GetLeftPart(UriPartial.Authority), checkoutOrigin, StringComparison.Ordinal);

    private static bool IsHttpsUrl(string value)
        => Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
           string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal);

    private static bool IsAllowedOrigin(Uri uri)
        => string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal) &&
           string.IsNullOrEmpty(uri.UserInfo) &&
           string.IsNullOrEmpty(uri.Query) &&
           string.IsNullOrEmpty(uri.Fragment) &&
           uri.AbsolutePath.TrimEnd('/').Length == 0;

    private static Dictionary<string, string> BuildMetadata(BillingOrder order) => new(StringComparer.Ordinal)
    {
        [MetadataOrderId] = order.OrderId.ToString("D"),
        [MetadataTenantId] = order.TenantId.ToString("D"),
        [MetadataSubscriptionId] = order.SubscriptionId.ToString("D"),
        [MetadataCatalogKey] = order.CatalogKey,
    };

    private static string? VerifySessionBinding(Session session, BillingOrder order, BillingProviderMode mode) =>
        VerifySessionIdentity(session, order, mode) is { } identityFailure
            ? identityFailure
            : VerifySessionPrice(session, order);

    private static string? VerifySessionIdentity(Session session, BillingOrder order, BillingProviderMode mode)
    {
        var mismatch = !MatchesOrderSession(session, order) ||
                       session.Livemode != IsLive(mode) ||
                       !string.Equals(session.Mode, SubscriptionMode, StringComparison.Ordinal) ||
                       (!string.IsNullOrWhiteSpace(session.SubscriptionId) &&
                        !string.IsNullOrWhiteSpace(order.ProviderSubscriptionId) &&
                        !string.Equals(session.SubscriptionId, order.ProviderSubscriptionId, StringComparison.Ordinal));
        return mismatch ? BillingFailureCodes.BindingMismatch : null;
    }

    private static bool MatchesOrderSession(Session session, BillingOrder order) =>
        !string.IsNullOrWhiteSpace(session.Id) &&
        string.Equals(session.ClientReferenceId, order.OrderId.ToString("D"), StringComparison.Ordinal) &&
        MetadataMatches(session.Metadata, order);

    private static string? VerifySessionPrice(Session session, BillingOrder order)
    {
        if (!TryExpectedCurrency(order.Lines, out var expectedCurrency) ||
            !TryExpectedTotal(order.Lines, out var expectedTotal))
        {
            return BillingFailureCodes.InvalidConfiguration;
        }

        if (!string.Equals(NormalizeCurrency(session.Currency), expectedCurrency, StringComparison.Ordinal))
        {
            return BillingFailureCodes.CurrencyMismatch;
        }

        // The canonical snapshot fixes the payable total even before the
        // subscription exists. A session created for another price must never
        // become the order's checkout binding.
        if (session.AmountTotal != expectedTotal)
        {
            return BillingFailureCodes.AmountMismatch;
        }

        var lineItems = session.LineItems;
        if (lineItems is null)
        {
            // Adoption is not authorized on an unverified amount alone. The caller
            // must fetch the complete line-item page before binding.
            return BillingFailureCodes.CheckoutRecoveryIncomplete;
        }

        var items = lineItems.Data;
        if (items is null || lineItems.HasMore || items.Count != order.Lines.Count)
        {
            return BillingFailureCodes.CheckoutRecoveryIncomplete;
        }

        string[] expectedPriceIds =
        [
            .. order.Lines
                .Select(static line => line.ProviderPriceId)
                .Order(StringComparer.Ordinal),
        ];
        string[] actualPriceIds =
        [
            .. items
                .Select(static item => item.Price?.Id ?? string.Empty)
                .Order(StringComparer.Ordinal),
        ];

        return !expectedPriceIds.SequenceEqual(actualPriceIds, StringComparer.Ordinal) ||
               items.Exists(static item => item.Quantity != 1)
            ? BillingFailureCodes.PriceMismatch
            : null;
    }

    private static string? VerifySessionAttemptWindow(Session session, CheckoutRecoveryState recovery) =>
        session.Created == default
            ? BillingFailureCodes.CheckoutRecoveryIncomplete
            : IsWithinAttemptWindow(session, recovery) switch
            {
                true => null,
                false => BillingFailureCodes.BindingMismatch,
            };

    private static bool IsWithinAttemptWindow(Session session, CheckoutRecoveryState recovery)
    {
        if (session.Created == default)
        {
            return false;
        }

        var created = AsUtc(session.Created);
        return created >= recovery.WindowStart && created <= recovery.WindowEnd;
    }

    private static string? VerifySubscriptionBinding(
        Subscription subscription,
        BillingOrder order,
        BillingProviderMode mode,
        string expectedCurrency)
    {
        if (subscription.Livemode != IsLive(mode) || !MetadataMatches(subscription.Metadata, order))
        {
            return BillingFailureCodes.BindingMismatch;
        }

        if (!string.Equals(NormalizeCurrency(subscription.Currency), expectedCurrency, StringComparison.Ordinal))
        {
            return BillingFailureCodes.CurrencyMismatch;
        }

        var items = subscription.Items?.Data;
        if (items is null || items.Count != order.Lines.Count)
        {
            return BillingFailureCodes.PriceMismatch;
        }

        string[] expectedPriceIds =
        [
            .. order.Lines
                .Select(static line => line.ProviderPriceId)
                .Order(StringComparer.Ordinal),
        ];
        string[] actualPriceIds =
        [
            .. items
                .Select(static item => item.Price?.Id ?? string.Empty)
                .Order(StringComparer.Ordinal),
        ];

        return !expectedPriceIds.SequenceEqual(actualPriceIds, StringComparer.Ordinal) ||
               items.Exists(static item => item.Quantity != 1)
            ? BillingFailureCodes.PriceMismatch
            : null;
    }

    private async Task<AccountEvidence> VerifyAccountAsync(CancellationToken cancellationToken)
    {
        if (_accounts is null || _accountId is null)
        {
            return new AccountEvidence(AccountId: null, FailureCode: BillingFailureCodes.InvalidConfiguration);
        }

        try
        {
            // The retrieve-account endpoint resolves the account the server key
            // authenticates as; it is the only verified identity evidence for
            // every price, checkout and payment fact this adapter returns.
            var account = await _accounts.GetSelfAsync(requestOptions: null, cancellationToken)
                .ConfigureAwait(false);
            var effectiveAccount = NormalizeOptional(account?.Id);
            return effectiveAccount is not null &&
                   string.Equals(effectiveAccount, _accountId, StringComparison.Ordinal)
                ? new AccountEvidence(AccountId: _accountId, FailureCode: null)
                : new AccountEvidence(AccountId: null, FailureCode: BillingFailureCodes.ProviderAccountMismatch);
        }
        catch (StripeException ex)
        {
            return new AccountEvidence(AccountId: null, FailureCode: MapProviderFailure(ex));
        }
        catch (HttpRequestException)
        {
            return new AccountEvidence(AccountId: null, FailureCode: BillingFailureCodes.ProviderUnavailable);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new AccountEvidence(AccountId: null, FailureCode: BillingFailureCodes.ProviderUnavailable);
        }
    }

#pragma warning disable SA1204 // Static config readers follow the account probe; both are private helpers.
    private static ClientSettings? ReadClientSettings(StripeCommerceOptions options, out string? failure)
    {
        failure = BillingFailureCodes.InvalidConfiguration;
        if (!TryParseMode(options.Mode, out var mode))
        {
            return null;
        }

        var apiKey = NormalizeOptional(options.SecretKey);
        if (apiKey is null || !KeyMatchesMode(apiKey, mode))
        {
            return null;
        }

        if (!TryNormalizeApiBase(options.ApiBaseUrl, mode, out var apiBase))
        {
            return null;
        }

        failure = null;
        return new ClientSettings(apiKey, apiBase);
    }

    private static bool TryValidateOrder(BillingOrder order, out string failureCode)
    {
        var valid = !string.IsNullOrWhiteSpace(order.CatalogKey) &&
                    order.CatalogKey.Length <= 200 &&
                    TryExpectedCurrency(order.Lines, out _) &&
                    TryExpectedTotal(order.Lines, out _);
        failureCode = valid ? string.Empty : BillingFailureCodes.InvalidConfiguration;
        return valid;
    }
#pragma warning restore SA1204

    private async Task<FundingLookup> FindFundingReferenceAsync(
        Invoice invoice,
        CancellationToken cancellationToken)
    {
        var payments = await TryLoadInvoicePaymentsAsync(invoice, cancellationToken).ConfigureAwait(false);
        if (payments is null)
        {
            return FundingLookup.ProviderUnavailable();
        }

        InvoicePayment? paid = null;
        var paidCount = 0;
        foreach (var payment in payments)
        {
            if (!string.Equals(payment.Status, "paid", StringComparison.Ordinal))
            {
                continue;
            }

            paid = payment;
            paidCount++;
        }

        if (paidCount != 1 || paid is null)
        {
            return FundingLookup.Mismatch();
        }

        // A paid invoice-payment entry is not proof that its funds were applied
        // to this invoice. Require the provider allocation, currency and mode to
        // agree with the settled invoice before following its funding reference.
        if (!string.Equals(paid.InvoiceId, invoice.Id, StringComparison.Ordinal)
            || paid.AmountPaid is not { } appliedAmount
            || appliedAmount != invoice.AmountPaid
            || !string.Equals(
                NormalizeCurrency(paid.Currency),
                NormalizeCurrency(invoice.Currency),
                StringComparison.Ordinal)
            || paid.Livemode != invoice.Livemode)
        {
            return FundingLookup.Mismatch();
        }

        var detail = paid.Payment;
        var type = NormalizeOptional(detail?.Type);
        var chargeId = NormalizeOptional(detail?.ChargeId);
        var paymentIntentId = NormalizeOptional(detail?.PaymentIntentId);
        return type switch
        {
            "charge" when chargeId is not null =>
                FundingLookup.Found(new FundingReference(ChargeId: chargeId, PaymentIntentId: null)),
            "payment_intent" when paymentIntentId is not null =>
                FundingLookup.Found(new FundingReference(ChargeId: null, PaymentIntentId: paymentIntentId)),
            _ => FundingLookup.Mismatch(),
        };
    }

    private async Task<List<InvoicePayment>?> TryLoadInvoicePaymentsAsync(
        Invoice invoice,
        CancellationToken cancellationToken)
    {
        List<InvoicePayment> payments = [];
        try
        {
            // The invoice object only embeds the first handful of payments, so the
            // funding record is always read from the complete paginated endpoint.
            await foreach (var payment in _invoicePayments!
                .ListAutoPagingAsync(
                    new InvoicePaymentListOptions { Invoice = invoice.Id, Limit = 100 },
                    requestOptions: null,
                    cancellationToken)
                .ConfigureAwait(false))
            {
                payments.Add(payment);
            }

            return payments;
        }
        catch (StripeException)
        {
            return null;
        }
        catch (HttpRequestException)
        {
            return null;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    private bool TryResolveExpectedLines(
        BillingPrice price,
        out List<(BillingPriceLine Line, string ProviderPriceId)> expectedLines,
        out string expectedCurrency)
    {
        expectedLines = [];
        expectedCurrency = string.Empty;
        if (!TryExpectedPriceCurrency(price.Lines, out expectedCurrency))
        {
            return false;
        }

        foreach (var line in price.Lines)
        {
            if (!_options.PriceIds.TryGetValue(line.Code, out var configuredId) ||
                string.IsNullOrWhiteSpace(configuredId))
            {
                return false;
            }

            expectedLines.Add((line, configuredId.Trim()));
        }

        return true;
    }

    private async Task<BillingPriceVerification> VerifyPricesAsync(
        List<(BillingPriceLine Line, string ProviderPriceId)> expectedLines,
        string expectedCurrency,
        BillingProviderMode mode,
        CancellationToken cancellationToken)
    {
        List<BillingVerifiedPriceLine> verified = [];
        foreach (var (line, providerPriceId) in expectedLines)
        {
            var providerPrice = await _prices!
                .GetAsync(providerPriceId, options: null, requestOptions: null, cancellationToken)
                .ConfigureAwait(false);
            if (!IsExpectedPrice(providerPrice, line, providerPriceId, expectedCurrency, mode))
            {
                return PriceFailure(BillingFailureCodes.PriceMismatch);
            }

            verified.Add(new BillingVerifiedPriceLine(
                line.Code,
                providerPrice.Id,
                providerPrice.UnitAmount!.Value,
                NormalizeCurrency(providerPrice.Currency)!,
                providerPrice.Recurring!.Interval,
                checked((int)providerPrice.Recurring.IntervalCount)));
        }

        return new BillingPriceVerification(
            BillingPriceVerificationStatus.Verified,
            mode,
            _accountId,
            verified,
            FailureCode: null);
    }

    private async Task<BillingCheckout> CreateOrRecoverAsync(
        BillingOrder order,
        bool allowCreate,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(order);

        if (!TryValidateOrder(order, out _))
        {
            return CheckoutFailure(BillingCheckoutStatus.Unavailable, BillingFailureCodes.InvalidConfiguration);
        }

        if (_mode is not { } mode ||
            _configurationFailure is not null ||
            _checkoutConfigurationFailure is not null ||
            _sessions is null ||
            _sessionCreates is null ||
            _subscriptions is null)
        {
            return CheckoutFailure(BillingCheckoutStatus.Unavailable, BillingFailureCodes.InvalidConfiguration);
        }

        AccountEvidence account;
        try
        {
            account = await VerifyAccountAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (allowCreate && cancellationToken.IsCancellationRequested)
        {
            // Cancellation before the create POST is dispatched proves no
            // request reached the provider. Report that distinction so the
            // worker can release the expired checkout lease and create again.
            // A cancellation after the POST starts must propagate: that send
            // is ambiguous and may only be resolved by lookup.
            return CheckoutFailure(BillingCheckoutStatus.Unavailable, mode, BillingFailureCodes.CreateNotDispatched);
        }

        if (account.FailureCode is { } accountFailure)
        {
            return CheckoutFailure(BillingCheckoutStatus.Unavailable, mode, accountFailure);
        }

        var now = _timeProvider.GetUtcNow();

        // The idempotency key belongs to the durable provider attempt, not the
        // immutable order intent. A first create after a long-pending order
        // must still use same-key recovery within its own retention window.
        var attemptedAt = order.AttemptedAt
            ?? (order.RequestedAt == default ? now : order.RequestedAt);

        // The adapter's own retention is the hard cap: a shorter effective
        // deadline decided by the durable worker state wins at both sends.
        var retentionDeadline = attemptedAt + IdempotencyRetention;
        var createDeadline = order.CreateDeadline is { } durable && durable < retentionDeadline
            ? durable
            : retentionDeadline;

        return order.CheckoutSessionId is not null || order.ProviderSubscriptionId is not null
            ? await RecoverBoundAsync(order, mode, cancellationToken).ConfigureAwait(false)
            : await RecoverUnboundAsync(order, mode, now, createDeadline, allowCreate, cancellationToken)
                .ConfigureAwait(false);
    }

    private async Task<BillingCheckout> RecoverUnboundAsync(
        BillingOrder order,
        BillingProviderMode mode,
        DateTimeOffset now,
        DateTimeOffset createDeadline,
        bool allowCreate,
        CancellationToken cancellationToken)
    {
        if (!allowCreate)
        {
            return await SearchAndAdoptAsync(order, mode, cancellationToken).ConfigureAwait(false);
        }

        // A durable veto or a closed retention window means a create may already
        // have escaped. Both are evaluated before the claim deadline: an
        // uncertain prior send must never be reported as a known no-dispatch.
        if (order.CreateForbidden || !CanSendCreate(now, createDeadline))
        {
            return await SearchAndAdoptAsync(order, mode, cancellationToken).ConfigureAwait(false);
        }

        // The claim deadline closing before the first send of this claim proves
        // no POST reached the provider, so a later claim may still create.
        return !CanDispatch(now, order.DispatchDeadline)
            ? CheckoutFailure(BillingCheckoutStatus.Unavailable, mode, BillingFailureCodes.CreateNotDispatched)
            : await CreateCoreAsync(order, mode, createDeadline, cancellationToken).ConfigureAwait(false);
    }

    private async Task<BillingCheckout> CreateCoreAsync(
        BillingOrder order,
        BillingProviderMode mode,
        DateTimeOffset createDeadline,
        CancellationToken cancellationToken)
    {
        // The durable deadline and the absolute claim deadline are checked at
        // every send, not only when the create path was selected: time may have
        // passed since that selection.
        var now = _timeProvider.GetUtcNow();
        if (!CanSendCreate(now, createDeadline))
        {
            // The retention window closed after the create path was selected; a
            // prior send may already have escaped, so only lookup is safe.
            return await SearchAndAdoptAsync(order, mode, cancellationToken).ConfigureAwait(false);
        }

        if (!CanDispatch(now, order.DispatchDeadline))
        {
            // No create has been sent on this claim, so the worker can release
            // the expired order lease and create again on a later claim.
            return CheckoutFailure(BillingCheckoutStatus.Unavailable, mode, BillingFailureCodes.CreateNotDispatched);
        }

        var options = BuildSessionOptions(order);
        var requestOptions = new RequestOptions { IdempotencyKey = BuildIdempotencyKey(order.OrderId) };
        var attempt = await CreateAttemptAsync(options, requestOptions, cancellationToken).ConfigureAwait(false);
        if (attempt.Session is not null)
        {
            return await ClassifySessionAsync(attempt.Session, order, mode, cancellationToken).ConfigureAwait(false);
        }

        if (!attempt.Retryable)
        {
            return CheckoutFailure(
                BillingCheckoutStatus.Unavailable,
                mode,
                attempt.FailureCode,
                replayForbidden: attempt.ReplayForbidden);
        }

        var retryNow = _timeProvider.GetUtcNow();
        if (!CanSendCreate(retryNow, createDeadline) || !CanDispatch(retryNow, order.DispatchDeadline))
        {
            // The failed send consumed the remaining same-key replay margin or
            // the claim deadline passed. Never issue the retry; an ambiguous
            // first create can only be resolved by lookup.
            return await SearchAndAdoptAsync(order, mode, cancellationToken).ConfigureAwait(false);
        }

        attempt = await CreateAttemptAsync(options, requestOptions, cancellationToken).ConfigureAwait(false);
        var status = attempt.Retryable ? BillingCheckoutStatus.Pending : BillingCheckoutStatus.Unavailable;
        return attempt.Session is not null
            ? await ClassifySessionAsync(attempt.Session, order, mode, cancellationToken).ConfigureAwait(false)
            : CheckoutFailure(status, mode, attempt.FailureCode, replayForbidden: attempt.ReplayForbidden);
    }

    private async Task<CreateAttempt> CreateAttemptAsync(
        SessionCreateOptions options,
        RequestOptions requestOptions,
        CancellationToken cancellationToken)
    {
        try
        {
            var session = await _sessionCreates!
                .CreateAsync(options, requestOptions, cancellationToken)
                .ConfigureAwait(false);
            return new CreateAttempt(session, FailureCode: null, Retryable: false, ReplayForbidden: false);
        }
        catch (StripeException ex)
        {
            var replayForbidden = IsReplayForbidden(ex);
            var failureCode = replayForbidden
                ? BillingFailureCodes.ProviderReplayForbidden
                : MapProviderFailure(ex);
            return new CreateAttempt(
                Session: null,
                FailureCode: failureCode,
                Retryable: !replayForbidden && ShouldRetryCreate(ex),
                ReplayForbidden: replayForbidden);
        }
        catch (HttpRequestException)
        {
            return new CreateAttempt(
                Session: null,
                FailureCode: BillingFailureCodes.ProviderUnavailable,
                Retryable: true,
                ReplayForbidden: false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new CreateAttempt(
                Session: null,
                FailureCode: BillingFailureCodes.ProviderUnavailable,
                Retryable: true,
                ReplayForbidden: false);
        }
    }

#pragma warning disable MA0051 // Known-id, subscription, discovery and create branches stay explicit about verified evidence.
    private async Task<BillingCheckout> RecoverBoundAsync(
        BillingOrder order,
        BillingProviderMode mode,
        CancellationToken cancellationToken)
    {
        var recovery = ResolveRecoveryState(order);
        var boundSession = await GetSessionOrNullAsync(order.CheckoutSessionId, cancellationToken).ConfigureAwait(false);
        if (boundSession is not null)
        {
            var windowFailure = VerifySessionAttemptWindow(boundSession, recovery);
            return windowFailure is null
                ? await ClassifySessionAsync(boundSession, order, mode, cancellationToken).ConfigureAwait(false)
                : CheckoutFailure(
                    BillingCheckoutStatus.Unavailable,
                    mode,
                    windowFailure,
                    boundSession.Id);
        }

        if (order.CheckoutSessionId is not null)
        {
            // A bound session lookup that returned no object is a transient or
            // missing provider read, not proof that checkout never existed.
            return CheckoutFailure(
                BillingCheckoutStatus.Unavailable,
                mode,
                BillingFailureCodes.ProviderUnavailable,
                order.CheckoutSessionId);
        }

        if (order.ProviderSubscriptionId is { } providerSubscriptionId)
        {
            if (IsWindowScanCursor(recovery.Cursor))
            {
                // Discovery already completed on an earlier claim; the raw cursor
                // resumes the fixed-window scan without re-reading search pages.
                return await ScanAttemptWindowAsync(
                    order,
                    mode,
                    recovery with { CandidateSubscriptionId = providerSubscriptionId },
                    searchIncomplete: false,
                    sessionListIncomplete: false,
                    rejectedFailure: null,
                    cancellationToken).ConfigureAwait(false);
            }

            // A known subscription still requires every filtered page to be
            // consumed; a first page is not authoritative while more remain.
            return await DiscoverFilteredSessionsAsync(
                order,
                mode,
                recovery with
                {
                    Cursor = PreservedFilteredCursor(recovery.Cursor),
                    CandidateSubscriptionId = providerSubscriptionId,
                },
                providerSubscriptionId,
                rejectedFailure: null,
                cancellationToken).ConfigureAwait(false);
        }

        // Bound recovery never creates: the bound identifiers were either
        // handled above or the durable binding is inconsistent, in which case
        // lookup-only discovery is the only safe path.
        return await SearchAndAdoptAsync(order, mode, cancellationToken).ConfigureAwait(false);
    }
#pragma warning restore MA0051

#pragma warning disable MA0051 // The discovery branches stay explicit about verified, rejected and partial evidence.
    private async Task<BillingCheckout> SearchAndAdoptAsync(
        BillingOrder order,
        BillingProviderMode mode,
        CancellationToken cancellationToken)
    {
        var recovery = ResolveRecoveryState(order);
        if (IsWindowScanCursor(recovery.Cursor))
        {
            // Search and filtered discovery were already conclusive; only the
            // fixed-window scan page token remains to resume.
            return await ScanAttemptWindowAsync(
                order,
                mode,
                recovery,
                searchIncomplete: false,
                sessionListIncomplete: false,
                rejectedFailure: null,
                cancellationToken).ConfigureAwait(false);
        }

        if (recovery.Cursor is { } filteredCursor &&
            filteredCursor.StartsWith(FilteredCursorPrefix, StringComparison.Ordinal) &&
            recovery.CandidateSubscriptionId is { } filteredSubscription)
        {
            return await DiscoverFilteredSessionsAsync(
                order,
                mode,
                recovery with { Cursor = filteredCursor },
                filteredSubscription,
                rejectedFailure: null,
                cancellationToken).ConfigureAwait(false);
        }

        if (recovery.Cursor is null && recovery.CandidateSubscriptionId is { } knownSubscription)
        {
            // Search was conclusive on an earlier claim with one verified
            // subscription. Re-read the filtered list from its first page so a
            // legacy or interrupted checkpoint can never skip unseen pages.
            return await DiscoverFilteredSessionsAsync(
                order,
                mode,
                recovery with { CandidateSubscriptionId = knownSubscription },
                knownSubscription,
                rejectedFailure: null,
                cancellationToken).ConfigureAwait(false);
        }

        return await SearchSubscriptionPagesAsync(order, mode, recovery, cancellationToken).ConfigureAwait(false);
    }

    private async Task<BillingCheckout> SearchSubscriptionPagesAsync(
        BillingOrder order,
        BillingProviderMode mode,
        CheckoutRecoveryState recovery,
        CancellationToken cancellationToken)
    {
        var page = recovery.Cursor is { } searchCursor &&
                   searchCursor.StartsWith(SearchCursorPrefix, StringComparison.Ordinal)
            ? searchCursor[SearchCursorPrefix.Length..]
            : null;
        if (string.IsNullOrWhiteSpace(page))
        {
            page = null;
        }

        var consumed = new HashSet<string>(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(page))
        {
            _ = consumed.Add(page);
        }

        var verifiedSubscriptionId = recovery.CandidateSubscriptionId;
        string? rejectedFailure = null;
        for (var attempt = 0; attempt < MaxDiscoveryPagesPerAttempt; attempt++)
        {
            var search = await SearchSubscriptionsAsync(order, page, cancellationToken).ConfigureAwait(false);
            if (search.Results is null)
            {
                return CheckoutFailure(
                    search.Retryable ? BillingCheckoutStatus.Pending : BillingCheckoutStatus.Unavailable,
                    mode,
                    search.FailureCode,
                    recovery: recovery with
                    {
                        Cursor = SearchCursor(page),
                        CandidateSubscriptionId = verifiedSubscriptionId,
                    });
            }

            var results = search.Results.Data;
            if (results is null)
            {
                return Incomplete(
                    recovery with
                    {
                        Cursor = SearchCursor(page),
                        CandidateSubscriptionId = verifiedSubscriptionId,
                    },
                    mode,
                    BillingFailureCodes.CheckoutRecoveryIncomplete);
            }

            var expectedCurrency = NormalizeCurrency(order.Lines[0].Currency);
            foreach (var candidate in results)
            {
                var candidateId = NormalizeOptional(candidate.Id);
                var failure = (expectedCurrency, candidateId) switch
                {
                    (null, _) => BillingFailureCodes.CurrencyMismatch,
                    (not null, null) => BillingFailureCodes.BindingMismatch,
                    (not null, _) => VerifySubscriptionBinding(candidate, order, mode, expectedCurrency),
                };

                if (failure is not null)
                {
                    rejectedFailure ??= failure;
                    continue;
                }

                if (verifiedSubscriptionId is null)
                {
                    verifiedSubscriptionId = candidateId;
                }
                else if (!string.Equals(verifiedSubscriptionId, candidateId, StringComparison.Ordinal))
                {
                    // A second binding-verified subscription may exist on any
                    // search page; never adopt either one.
                    return CheckoutFailure(
                        BillingCheckoutStatus.Unavailable,
                        mode,
                        BillingFailureCodes.CheckoutConflict,
                        recovery: recovery with
                        {
                            Cursor = null,
                            CandidateSessionId = null,
                            CandidateSubscriptionId = null,
                        });
                }
            }

            if (!search.Results.HasMore)
            {
                return verifiedSubscriptionId is null
                    ? await ScanAttemptWindowAsync(
                        order,
                        mode,
                        recovery with { Cursor = null, CandidateSubscriptionId = null },
                        searchIncomplete: false,
                        sessionListIncomplete: false,
                        rejectedFailure,
                        cancellationToken).ConfigureAwait(false)
                    : await DiscoverFilteredSessionsAsync(
                        order,
                        mode,
                        recovery with
                        {
                            Cursor = null,
                            CandidateSubscriptionId = verifiedSubscriptionId,
                        },
                        verifiedSubscriptionId,
                        rejectedFailure,
                        cancellationToken).ConfigureAwait(false);
            }

            var nextPage = NormalizeOptional(search.Results.NextPage);
            if (nextPage is null || !consumed.Add(nextPage))
            {
                // Without an advancing provider token the remaining search
                // results stay unseen; keep the search phase checkpointed so
                // no later claim can mistake this for conclusive discovery.
                return Incomplete(
                    recovery with
                    {
                        Cursor = SearchCursor(page),
                        CandidateSubscriptionId = verifiedSubscriptionId,
                    },
                    mode,
                    BillingFailureCodes.CheckoutRecoveryIncomplete);
            }

            page = nextPage;
        }

        // The bounded chunk is exhausted while search still has pages. Persist
        // the next page token so the next claim resumes instead of restarting.
        return Incomplete(
            recovery with
            {
                Cursor = SearchCursor(page),
                CandidateSubscriptionId = verifiedSubscriptionId,
            },
            mode,
            BillingFailureCodes.CheckoutRecoveryIncomplete);
    }

    private async Task<BillingCheckout> DiscoverFilteredSessionsAsync(
        BillingOrder order,
        BillingProviderMode mode,
        CheckoutRecoveryState recovery,
        string subscriptionId,
        string? rejectedFailure,
        CancellationToken cancellationToken)
    {
        var cursor = FilteredCursorValue(recovery.Cursor);
        var consumed = new HashSet<string>(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(cursor))
        {
            _ = consumed.Add(cursor);
        }

        var candidateSessionId = recovery.CandidateSessionId;
        for (var attempt = 0; attempt < MaxDiscoveryPagesPerAttempt; attempt++)
        {
            var sessions = await ListSessionsAsync(subscriptionId, cursor, cancellationToken).ConfigureAwait(false);
            if (sessions.Sessions is null)
            {
                return CheckoutFailure(
                    sessions.Retryable ? BillingCheckoutStatus.Pending : BillingCheckoutStatus.Unavailable,
                    mode,
                    sessions.FailureCode,
                    recovery: recovery with
                    {
                        Cursor = FilteredCursor(cursor),
                        CandidateSessionId = candidateSessionId,
                        CandidateSubscriptionId = subscriptionId,
                    });
            }

            var pageSessions = sessions.Sessions.Data;
            if (pageSessions is null)
            {
                return Incomplete(
                    recovery with
                    {
                        Cursor = FilteredCursor(cursor),
                        CandidateSessionId = candidateSessionId,
                        CandidateSubscriptionId = subscriptionId,
                    },
                    mode,
                    BillingFailureCodes.CheckoutRecoveryIncomplete);
            }

            foreach (var session in pageSessions)
            {
                var observedSubscription = NormalizeOptional(session.SubscriptionId);
                if (observedSubscription is not null &&
                    !string.Equals(observedSubscription, subscriptionId, StringComparison.Ordinal))
                {
                    // A filtered page must only contain the requested
                    // subscription; anything else is unusable evidence.
                    rejectedFailure ??= BillingFailureCodes.BindingMismatch;
                    continue;
                }

                var bindingFailure = VerifySessionIdentity(session, order, mode);
                if (bindingFailure is not null)
                {
                    if (MatchesOrderSession(session, order))
                    {
                        rejectedFailure ??= bindingFailure;
                    }

                    continue;
                }

                if (candidateSessionId is null)
                {
                    candidateSessionId = session.Id;
                }
                else if (!string.Equals(candidateSessionId, session.Id, StringComparison.Ordinal))
                {
                    return CheckoutFailure(
                        BillingCheckoutStatus.Unavailable,
                        mode,
                        BillingFailureCodes.CheckoutConflict,
                        recovery: recovery with
                        {
                            Cursor = null,
                            CandidateSessionId = null,
                            CandidateSubscriptionId = null,
                        });
                }
            }

            var last = pageSessions.LastOrDefault()?.Id;
            if (!sessions.Sessions.HasMore)
            {
                // The complete filtered list is still only discovery evidence:
                // the fixed-window scan proves the candidate lies inside the
                // durable attempt window before anything is adopted.
                return await ScanAttemptWindowAsync(
                    order,
                    mode,
                    recovery with
                    {
                        Cursor = null,
                        CandidateSessionId = candidateSessionId,
                        CandidateSubscriptionId = subscriptionId,
                    },
                    searchIncomplete: false,
                    sessionListIncomplete: false,
                    rejectedFailure,
                    cancellationToken).ConfigureAwait(false);
            }

            if (string.IsNullOrWhiteSpace(last) || !consumed.Add(last))
            {
                return Incomplete(
                    recovery with
                    {
                        Cursor = FilteredCursor(cursor),
                        CandidateSessionId = candidateSessionId,
                        CandidateSubscriptionId = subscriptionId,
                    },
                    mode,
                    BillingFailureCodes.CheckoutRecoveryIncomplete);
            }

            cursor = last;
        }

        // Persist the filtered page cursor so a restart resumes this branch.
        return Incomplete(
            recovery with
            {
                Cursor = FilteredCursor(cursor),
                CandidateSessionId = candidateSessionId,
                CandidateSubscriptionId = subscriptionId,
            },
            mode,
            BillingFailureCodes.CheckoutRecoveryIncomplete);
    }

#pragma warning disable SA1204 // Cursor codecs sit beside the discovery branch that persists them.
    private static string SearchCursor(string? page) => SearchCursorPrefix + (page ?? string.Empty);

    private static string FilteredCursor(string? cursor) => FilteredCursorPrefix + (cursor ?? string.Empty);

    private static string? FilteredCursorValue(string? cursor)
    {
        var value = cursor?.StartsWith(FilteredCursorPrefix, StringComparison.Ordinal) == true
            ? cursor[FilteredCursorPrefix.Length..]
            : null;
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    private static string? PreservedFilteredCursor(string? cursor) =>
        cursor?.StartsWith(FilteredCursorPrefix, StringComparison.Ordinal) == true
            ? cursor
            : null;

    private static string WindowCursor(string? cursor) => WindowCursorPrefix + (cursor ?? string.Empty);

    private static string? WindowCursorValue(string? cursor)
    {
        var value = cursor?.StartsWith(WindowCursorPrefix, StringComparison.Ordinal) == true
            ? cursor[WindowCursorPrefix.Length..]
            : null;
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    private static bool IsWindowScanCursor(string? cursor) =>
        cursor?.StartsWith(WindowCursorPrefix, StringComparison.Ordinal) == true;
#pragma warning restore SA1204, MA0051

    private CheckoutRecoveryState ResolveRecoveryState(BillingOrder order)
    {
        if (order.CheckoutRecovery is { } persisted && persisted.WindowStart < persisted.WindowEnd)
        {
            return persisted;
        }

        var now = _timeProvider.GetUtcNow();
        var start = order.RequestedAt == default ? now.AddHours(-1) : order.RequestedAt.AddHours(-1);
        if (start >= now)
        {
            start = now.AddHours(-1);
        }

        // A synthesized window keeps a visibility grace before an empty scan
        // may be read as confirmed absence. Normal worker recovery persists the
        // first attempt's window instead of reaching this fallback.
        return new CheckoutRecoveryState(
            start,
            now.Add(RecoveryVisibilityGrace),
            Cursor: null,
            CandidateSessionId: null,
            CandidateSubscriptionId: null);
    }

#pragma warning disable MA0051 // One provider scan chunk stays explicit about cursor and candidate handling.
    private async Task<BillingCheckout> ScanAttemptWindowAsync(
        BillingOrder order,
        BillingProviderMode mode,
        CheckoutRecoveryState recovery,
        bool searchIncomplete,
        bool sessionListIncomplete,
        string? rejectedFailure,
        CancellationToken cancellationToken)
    {
        const int maxPagesPerAttempt = 10;
        var cursor = WindowCursorValue(recovery.Cursor);
        var advancedCursors = new HashSet<string>(StringComparer.Ordinal);
        if (cursor is not null)
        {
            _ = advancedCursors.Add(cursor);
        }

        var candidateSessionId = recovery.CandidateSessionId;
        var candidateSubscriptionId = recovery.CandidateSubscriptionId;
        Session? candidate = null;
        var options = new SessionListOptions
        {
            Limit = 100,
            StartingAfter = cursor,
            Created = new DateRangeOptions
            {
                GreaterThanOrEqual = recovery.WindowStart.UtcDateTime,
                LessThanOrEqual = recovery.WindowEnd.UtcDateTime,
            },
        };

        for (var page = 0; page < maxPagesPerAttempt; page++)
        {
            StripeList<Session> sessions;
            try
            {
                sessions = await _sessions!.ListAsync(options, requestOptions: null, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (StripeException ex)
            {
                var failureCode = ex.HttpStatusCode == HttpStatusCode.NotFound
                    ? BillingFailureCodes.CheckoutRecoveryIncomplete
                    : MapProviderFailure(ex);
                return Incomplete(
                    recovery with
                    {
                        Cursor = WindowCursor(cursor),
                        CandidateSessionId = candidateSessionId,
                        CandidateSubscriptionId = candidateSubscriptionId,
                    },
                    mode,
                    failureCode);
            }
            catch (HttpRequestException)
            {
                return Incomplete(
                    recovery with
                    {
                        Cursor = WindowCursor(cursor),
                        CandidateSessionId = candidateSessionId,
                        CandidateSubscriptionId = candidateSubscriptionId,
                    },
                    mode,
                    BillingFailureCodes.ProviderUnavailable);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return Incomplete(
                    recovery with
                    {
                        Cursor = WindowCursor(cursor),
                        CandidateSessionId = candidateSessionId,
                        CandidateSubscriptionId = candidateSubscriptionId,
                    },
                    mode,
                    BillingFailureCodes.ProviderUnavailable);
            }

            var pageSessions = sessions.Data;
            if (pageSessions is null)
            {
                return Incomplete(
                    recovery with
                    {
                        Cursor = WindowCursor(cursor),
                        CandidateSessionId = candidateSessionId,
                        CandidateSubscriptionId = candidateSubscriptionId,
                    },
                    mode,
                    BillingFailureCodes.CheckoutRecoveryIncomplete);
            }

            foreach (var session in pageSessions)
            {
                var bindingFailure = VerifySessionIdentity(session, order, mode);
                if (bindingFailure is not null)
                {
                    // Only a session that belongs to this order can carry a
                    // meaningful price or binding conflict; unrelated pages are
                    // expected provider noise inside the attempt window.
                    if (MatchesOrderSession(session, order))
                    {
                        rejectedFailure ??= bindingFailure;
                    }

                    continue;
                }

                // The provider filters by creation instant, but a restarted
                // scan must never trust a session outside the durable window.
                if (!IsWithinAttemptWindow(session, recovery))
                {
                    continue;
                }

                var sessionSubscriptionId = NormalizeOptional(session.SubscriptionId);
                if (candidateSessionId is null)
                {
                    candidateSessionId = session.Id;
                    candidateSubscriptionId ??= sessionSubscriptionId;
                    candidate = session;
                    continue;
                }

                if (!string.Equals(candidateSessionId, session.Id, StringComparison.Ordinal))
                {
                    // Two distinct binding-verified sessions cannot be narrowed
                    // automatically; adopt neither and surface the conflict.
                    // A conflict may span pages. Never resume after the page
                    // that exposed the second candidate: the next retry must
                    // rescan from the start so both candidates remain visible.
                    return CheckoutFailure(
                        BillingCheckoutStatus.Unavailable,
                        mode,
                        BillingFailureCodes.CheckoutConflict,
                        recovery: recovery with
                        {
                            Cursor = null,
                            CandidateSessionId = null,
                            CandidateSubscriptionId = null,
                        });
                }

                candidate = session;
                if (candidateSubscriptionId is null)
                {
                    candidateSubscriptionId = sessionSubscriptionId;
                }
                else if (sessionSubscriptionId is not null &&
                         !string.Equals(candidateSubscriptionId, sessionSubscriptionId, StringComparison.Ordinal))
                {
                    // A conflict may span pages. Never resume after the page
                    // that exposed the second candidate: the next retry must
                    // rescan from the start so both candidates remain visible.
                    return CheckoutFailure(
                        BillingCheckoutStatus.Unavailable,
                        mode,
                        BillingFailureCodes.CheckoutConflict,
                        recovery: recovery with
                        {
                            Cursor = null,
                            CandidateSessionId = null,
                            CandidateSubscriptionId = null,
                        });
                }
            }

            var last = pageSessions.LastOrDefault()?.Id;

            // A page that ends at the requested cursor, or at any cursor already
            // consumed in this chunk, did not advance. Keep the checkpoint bounded
            // instead of replaying pages to the budget, and never treat a stalled
            // scan as conclusive absence.
            if (!string.IsNullOrWhiteSpace(last) && !advancedCursors.Add(last))
            {
                return Incomplete(
                    recovery with
                    {
                        Cursor = WindowCursor(cursor),
                        CandidateSessionId = candidateSessionId,
                        CandidateSubscriptionId = candidateSubscriptionId,
                    },
                    mode,
                    BillingFailureCodes.CheckoutRecoveryIncomplete);
            }

            if (!sessions.HasMore)
            {
                return await CompleteAttemptWindowScanAsync(
                    order,
                    mode,
                    recovery,
                    candidateSessionId,
                    candidateSubscriptionId,
                    candidate,
                    searchIncomplete,
                    sessionListIncomplete,
                    rejectedFailure,
                    cancellationToken).ConfigureAwait(false);
            }

            if (string.IsNullOrWhiteSpace(last))
            {
                return Incomplete(
                    recovery with
                    {
                        Cursor = WindowCursor(cursor),
                        CandidateSessionId = candidateSessionId,
                        CandidateSubscriptionId = candidateSubscriptionId,
                    },
                    mode,
                    BillingFailureCodes.CheckoutRecoveryIncomplete);
            }

            cursor = last;
            options.StartingAfter = cursor;
        }

        // The bounded chunk is exhausted while the provider still has pages.
        // Persist the cursor and candidate so a restart resumes instead of
        // rescanning the same ten pages forever.
        return Incomplete(
            recovery with
            {
                Cursor = WindowCursor(cursor),
                CandidateSessionId = candidateSessionId,
                CandidateSubscriptionId = candidateSubscriptionId,
            },
            mode,
            BillingFailureCodes.CheckoutRecoveryIncomplete);
    }
#pragma warning restore MA0051

#pragma warning disable MA0051 // Response branches stay explicit about partial evidence and the bound outcome.
    private async Task<BillingCheckout> CompleteAttemptWindowScanAsync(
        BillingOrder order,
        BillingProviderMode mode,
        CheckoutRecoveryState recovery,
        string? candidateSessionId,
        string? candidateSubscriptionId,
        Session? candidate,
        bool searchIncomplete,
        bool sessionListIncomplete,
        string? rejectedFailure,
        CancellationToken cancellationToken)
    {
        if (candidateSessionId is null)
        {
            // A partially visible subscription search, a partial filtered session
            // list, or a known provider subscription is not authoritative absence.
            // Reset the scan and retry without creating a session while keeping
            // the known subscription evidence.
            return (searchIncomplete || sessionListIncomplete, candidateSubscriptionId, rejectedFailure) switch
            {
                (true, _, _) => Incomplete(
                    recovery with
                    {
                        Cursor = null,
                        CandidateSessionId = null,
                        CandidateSubscriptionId = candidateSubscriptionId,
                    },
                    mode,
                    BillingFailureCodes.CheckoutRecoveryIncomplete),
                (false, { } knownSubscription, _) => Incomplete(
                    recovery with { Cursor = null, CandidateSessionId = null, CandidateSubscriptionId = knownSubscription },
                    mode,
                    BillingFailureCodes.CheckoutRecoveryIncomplete),
                (false, _, { } failure) => CheckoutFailure(BillingCheckoutStatus.Unavailable, mode, failure, recovery: recovery),

                // An empty page only proves absence after the durable attempt
                // window has closed; before then the provider may not yet expose
                // a session the ambiguous create produced. Keep the intent
                // actionable and never create a second session.
                _ => Incomplete(
                    recovery with
                    {
                        Cursor = null,
                        CandidateSessionId = null,
                        CandidateSubscriptionId = null,
                    },
                    mode,
                    BillingFailureCodes.CheckoutRecoveryIncomplete),
            };
        }

        if (searchIncomplete || sessionListIncomplete)
        {
            // Discovery still has unseen pages that could expose a second binding
            // match. Keep the verified candidate as evidence but never bind it
            // from partial provider evidence; restart the incomplete discovery.
            return Incomplete(
                recovery with
                {
                    Cursor = null,
                    CandidateSessionId = candidateSessionId,
                    CandidateSubscriptionId = candidateSubscriptionId,
                },
                mode,
                BillingFailureCodes.CheckoutRecoveryIncomplete);
        }

        if (candidate is null || !string.Equals(candidate.Id, candidateSessionId, StringComparison.Ordinal))
        {
            candidate = await GetSessionOrNullAsync(candidateSessionId, cancellationToken).ConfigureAwait(false);
            if (candidate is null)
            {
                // The verified candidate vanished mid-scan; restart the fixed
                // window instead of trusting a stale cursor.
                return Incomplete(
                    recovery with { Cursor = null, CandidateSessionId = null, CandidateSubscriptionId = null },
                    mode,
                    BillingFailureCodes.CheckoutRecoveryIncomplete);
            }
        }

        if (!IsWithinAttemptWindow(candidate, recovery))
        {
            // A persisted candidate can only be adopted while it remains inside
            // the immutable attempt window; otherwise restart the scan.
            return Incomplete(
                recovery with { Cursor = null, CandidateSessionId = null, CandidateSubscriptionId = null },
                mode,
                BillingFailureCodes.CheckoutRecoveryIncomplete);
        }

        if (!await EnsureLineItemsAsync(candidate, cancellationToken).ConfigureAwait(false))
        {
            return Incomplete(
                recovery with { Cursor = null, CandidateSessionId = null, CandidateSubscriptionId = null },
                mode,
                BillingFailureCodes.CheckoutRecoveryIncomplete);
        }

        var bindingFailure = VerifySessionBinding(candidate, order, mode);
        if (bindingFailure is not null)
        {
            return CheckoutFailure(BillingCheckoutStatus.Unavailable, mode, bindingFailure, candidate.Id);
        }

        var serverSubscriptionId = NormalizeOptional(candidate.SubscriptionId);
        return candidateSubscriptionId is not null &&
               serverSubscriptionId is not null &&
               !string.Equals(candidateSubscriptionId, serverSubscriptionId, StringComparison.Ordinal)
            ? CheckoutFailure(
                BillingCheckoutStatus.Unavailable,
                mode,
                BillingFailureCodes.CheckoutConflict,
                candidate.Id,
                recovery: recovery with
                {
                    // The server contradicts the saved candidate subscription.
                    // Clear every resumable position so the next attempt performs
                    // fresh discovery instead of trusting stale provider evidence.
                    Cursor = null,
                    CandidateSessionId = null,
                    CandidateSubscriptionId = null,
                })
            : ClassifyVerifiedSession(candidate, order, mode);
    }
#pragma warning restore MA0051

    private BillingCheckout Incomplete(
        CheckoutRecoveryState recovery,
        BillingProviderMode mode,
        string failureCode) =>
        CheckoutFailure(BillingCheckoutStatus.Unavailable, mode, failureCode, recovery: recovery);

    private async Task<SearchAttempt> SearchSubscriptionsAsync(
        BillingOrder order,
        string? page,
        CancellationToken cancellationToken)
    {
        try
        {
            var results = await _subscriptions!.SearchAsync(
                    new SubscriptionSearchOptions
                    {
                        Query = $"metadata['{MetadataOrderId}']:'{order.OrderId:D}'",
                        Limit = DiscoveryPageSize,
                        Page = page,
                    },
                    requestOptions: null,
                    cancellationToken)
                .ConfigureAwait(false);
            return SearchAttempt.Success(results);
        }
        catch (StripeException ex)
        {
            return SearchAttempt.Failure(MapProviderFailure(ex), retryable: IsAmbiguous(ex));
        }
        catch (HttpRequestException)
        {
            return SearchAttempt.Failure(BillingFailureCodes.ProviderUnavailable, retryable: true);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return SearchAttempt.Failure(BillingFailureCodes.ProviderUnavailable, retryable: true);
        }
    }

    private async Task<BillingCheckout> ClassifySessionAsync(
        Session session,
        BillingOrder order,
        BillingProviderMode mode,
        CancellationToken cancellationToken)
    {
        return await EnsureLineItemsAsync(session, cancellationToken).ConfigureAwait(false)
            ? ClassifyVerifiedSession(session, order, mode)
            : CheckoutFailure(
                BillingCheckoutStatus.Unavailable,
                mode,
                BillingFailureCodes.CheckoutRecoveryIncomplete,
                session.Id);
    }

    private async Task<bool> EnsureLineItemsAsync(
        Session session,
        CancellationToken cancellationToken)
    {
        if (session.LineItems is not null)
        {
            return true;
        }

        try
        {
            session.LineItems = await _sessionLineItems!.ListAsync(
                    session.Id,
                    new SessionLineItemListOptions { Limit = 100 },
                    requestOptions: null,
                    cancellationToken)
                .ConfigureAwait(false);
            return session.LineItems is not null;
        }
        catch (StripeException)
        {
            return false;
        }
        catch (HttpRequestException)
        {
            return false;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    private BillingCheckout ClassifyVerifiedSession(Session session, BillingOrder order, BillingProviderMode mode)
    {
        var bindingFailure = VerifySessionBinding(session, order, mode);
        if (bindingFailure is not null)
        {
            return CheckoutFailure(BillingCheckoutStatus.Unavailable, mode, bindingFailure, session.Id);
        }

        if (string.Equals(session.Status, "complete", StringComparison.Ordinal))
        {
            return CheckoutFailure(BillingCheckoutStatus.Pending, mode, BillingFailureCodes.CheckoutUnavailable, session.Id);
        }

        DateTimeOffset? expiresAt = session.ExpiresAt == default ? null : AsUtc(session.ExpiresAt);
        if (string.Equals(session.Status, "expired", StringComparison.Ordinal) ||
            (string.Equals(session.Status, "open", StringComparison.Ordinal) &&
             expiresAt is { } expiredAt &&
             expiredAt <= _timeProvider.GetUtcNow()))
        {
            return CheckoutFailure(BillingCheckoutStatus.Unavailable, mode, BillingFailureCodes.CheckoutExpired, session.Id);
        }

        var usable = string.Equals(session.Status, "open", StringComparison.Ordinal) &&
                     expiresAt is not null &&
                     _checkoutOrigin is not null &&
                     !string.IsNullOrWhiteSpace(session.Url) &&
                     IsAllowedCheckoutUrl(session.Url, _checkoutOrigin);
        return usable
            ? new BillingCheckout(
                BillingCheckoutStatus.Created,
                session.Id,
                session.Url,
                mode,
                _accountId,
                expiresAt,
                FailureCode: null)
            : CheckoutFailure(BillingCheckoutStatus.Unavailable, mode, BillingFailureCodes.CheckoutUnavailable, session.Id);
    }

    private async Task<Session?> GetSessionOrNullAsync(string? sessionId, CancellationToken cancellationToken)
    {
        if (sessionId is null)
        {
            return null;
        }

        try
        {
            return await _sessions!.GetAsync(sessionId, options: null, requestOptions: null, cancellationToken).ConfigureAwait(false);
        }
        catch (StripeException)
        {
            return null;
        }
        catch (HttpRequestException)
        {
            return null;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    private async Task<ListAttempt> ListSessionsAsync(
        string subscriptionId,
        string? startingAfter,
        CancellationToken cancellationToken)
    {
        try
        {
            var sessions = await _sessions!.ListAsync(
                    new SessionListOptions
                    {
                        Subscription = subscriptionId,
                        Limit = DiscoveryPageSize,
                        StartingAfter = startingAfter,
                    },
                    requestOptions: null,
                    cancellationToken)
                .ConfigureAwait(false);
            return ListAttempt.Success(sessions);
        }
        catch (StripeException ex)
        {
            return ListAttempt.Failure(
                ex.HttpStatusCode == HttpStatusCode.NotFound
                    ? BillingFailureCodes.CheckoutUnavailable
                    : MapProviderFailure(ex),
                retryable: IsAmbiguous(ex));
        }
        catch (HttpRequestException)
        {
            return ListAttempt.Failure(BillingFailureCodes.ProviderUnavailable, retryable: true);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return ListAttempt.Failure(BillingFailureCodes.ProviderUnavailable, retryable: true);
        }
    }

    private async Task<Subscription?> GetSubscriptionAsync(
        string subscriptionId,
        CancellationToken cancellationToken)
    {
        try
        {
            return await _subscriptions!
                .GetAsync(subscriptionId, options: null, requestOptions: null, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (StripeException)
        {
            return null;
        }
        catch (HttpRequestException)
        {
            return null;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    private async Task<Invoice?> GetInvoiceAsync(string invoiceId, CancellationToken cancellationToken)
    {
        try
        {
            return await _invoices!
                .GetAsync(invoiceId, options: null, requestOptions: null, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (StripeException)
        {
            return null;
        }
        catch (HttpRequestException)
        {
            return null;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    private async Task<Charge?> GetChargeAsync(string chargeId, CancellationToken cancellationToken)
    {
        try
        {
            return await _charges!
                .GetAsync(chargeId, options: null, requestOptions: null, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (StripeException)
        {
            return null;
        }
        catch (HttpRequestException)
        {
            return null;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    private async Task<PaymentIntent?> GetPaymentIntentAsync(
        string paymentIntentId,
        CancellationToken cancellationToken)
    {
        try
        {
            return await _paymentIntents!
                .GetAsync(paymentIntentId, options: null, requestOptions: null, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (StripeException)
        {
            return null;
        }
        catch (HttpRequestException)
        {
            return null;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    private async Task<DisputeEvidence> LoadDisputeEvidenceAsync(string chargeId, CancellationToken cancellationToken)
    {
        try
        {
            // A lost dispute reverses the funding just like a refund. Won or
            // otherwise resolved warnings keep the charge valid, but incomplete
            // dispute pages or unknown statuses must never be read as valid funding.
            var disputes = await _disputes!.ListAsync(
                    new DisputeListOptions { Charge = chargeId, Limit = 100 },
                    requestOptions: null,
                    cancellationToken)
                .ConfigureAwait(false);
            var data = disputes.Data;
            return data is null || disputes.HasMore ? DisputeEvidence.Unknown : ClassifyDisputes(data);
        }
        catch (StripeException)
        {
            return DisputeEvidence.Unknown;
        }
        catch (HttpRequestException)
        {
            return DisputeEvidence.Unknown;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return DisputeEvidence.Unknown;
        }
    }

    private SessionCreateOptions BuildSessionOptions(BillingOrder order)
    {
        var metadata = BuildMetadata(order);

        // Stripe rejects payment_intent_data and invoice_creation in subscription mode.
        // Subscription metadata is the supported way to bind the recurring subscription.
        return new SessionCreateOptions
        {
            Mode = SubscriptionMode,
            ClientReferenceId = order.OrderId.ToString("D"),
            SuccessUrl = ExpandReturnUrl(_successUrlTemplate!, order.OrderId),
            CancelUrl = ExpandReturnUrl(_cancelUrlTemplate!, order.OrderId),
            AllowPromotionCodes = false,
            AutomaticTax = new SessionAutomaticTaxOptions { Enabled = false },
            Metadata = metadata,
            LineItems = [.. order.Lines.Select(static line => new SessionLineItemOptions { Price = line.ProviderPriceId, Quantity = 1 })],
            SubscriptionData = new SessionSubscriptionDataOptions
            {
                Metadata = new Dictionary<string, string>(metadata, StringComparer.Ordinal),
            },
        };
    }

    private BillingCheckout CheckoutFailure(
        BillingCheckoutStatus status,
        string? failureCode,
        string? sessionId = null,
        CheckoutRecoveryState? recovery = null,
        bool replayForbidden = false)
        => CheckoutFailure(status, _mode ?? BillingProviderMode.Test, failureCode, sessionId, recovery, replayForbidden);

    private BillingCheckout CheckoutFailure(
        BillingCheckoutStatus status,
        BillingProviderMode mode,
        string? failureCode,
        string? sessionId = null,
        CheckoutRecoveryState? recovery = null,
        bool replayForbidden = false)
        => new(
            Status: status,
            ProviderSessionId: sessionId,
            CheckoutUrl: null,
            Mode: mode,
            AccountId: _accountId,
            ExpiresAt: null,
            FailureCode: failureCode)
        {
            Recovery = recovery,
            ReplayForbidden = replayForbidden,
        };

    private BillingPriceVerification PriceFailure(string failureCode)
        => new(
            BillingPriceVerificationStatus.Unavailable,
            _mode ?? BillingProviderMode.Test,
            _accountId,
            [],
            failureCode);

    private ReconcileState? CreateState(BillingOrder order, DateTimeOffset now)
    {
        var currency = string.Empty;
        var total = 0L;
        var mode = _mode;
        var unavailable = mode is null ||
                          _configurationFailure is not null ||
                          _sessions is null ||
                          _subscriptions is null ||
                          _invoices is null ||
                          _invoicePayments is null ||
                          _paymentIntents is null ||
                          _charges is null ||
                          _disputes is null ||
                          !TryExpectedCurrency(order.Lines, out currency) ||
                          !TryExpectedTotal(order.Lines, out total);
        return unavailable ? null : new ReconcileState(order, mode.GetValueOrDefault(), now, currency, total);
    }

    private async Task<BillingReconciliation?> LoadSessionAsync(
        ReconcileState state,
        CancellationToken cancellationToken)
    {
        if (state.Order.CheckoutSessionId is null)
        {
            state.SubscriptionId = state.Order.ProviderSubscriptionId;
            return null;
        }

        var session = await GetSessionOrNullAsync(state.Order.CheckoutSessionId, cancellationToken)
            .ConfigureAwait(false);
        if (session is null)
        {
            return Reconciliation(state, BillingEvidenceStatus.Unavailable, BillingFailureCodes.ProviderUnavailable, sessionId: state.Order.CheckoutSessionId);
        }

        if (!await EnsureLineItemsAsync(session, cancellationToken).ConfigureAwait(false))
        {
            return Reconciliation(
                state,
                BillingEvidenceStatus.Unavailable,
                BillingFailureCodes.CheckoutRecoveryIncomplete,
                sessionId: session.Id);
        }

        var bindingFailure = VerifySessionBinding(session, state.Order, state.Mode);
        if (bindingFailure is not null)
        {
            return Reconciliation(state, BillingEvidenceStatus.Mismatch, bindingFailure, sessionId: session.Id);
        }

        state.SessionId = session.Id;
        state.SubscriptionId = state.Order.ProviderSubscriptionId ?? session.SubscriptionId;
        if (!string.IsNullOrWhiteSpace(session.SubscriptionId) &&
            !string.IsNullOrWhiteSpace(state.Order.ProviderSubscriptionId) &&
            !string.Equals(session.SubscriptionId, state.Order.ProviderSubscriptionId, StringComparison.Ordinal))
        {
            return Reconciliation(state, BillingEvidenceStatus.Mismatch, BillingFailureCodes.BindingMismatch, sessionId: session.Id);
        }

        // An expired unpaid session is terminal: the provider will never complete it,
        // so the verification job must settle instead of polling forever.
        return string.IsNullOrWhiteSpace(state.SubscriptionId) && IsTerminalUnpaidSession(session, state.Now)
            ? Reconciliation(state, BillingEvidenceStatus.Canceled, failureCode: null, sessionId: session.Id)
            : null;
    }

    private async Task<BillingReconciliation?> LoadSubscriptionAsync(
        ReconcileState state,
        CancellationToken cancellationToken)
    {
        var subscription = await GetSubscriptionAsync(state.SubscriptionId!, cancellationToken).ConfigureAwait(false);
        if (subscription is null)
        {
            return Reconciliation(state, BillingEvidenceStatus.Unavailable, BillingFailureCodes.ProviderUnavailable, subscriptionId: state.SubscriptionId);
        }

        var bindingFailure = VerifySubscriptionBinding(subscription, state.Order, state.Mode, state.Currency);
        if (bindingFailure is not null)
        {
            return Reconciliation(state, BillingEvidenceStatus.Mismatch, bindingFailure, subscriptionId: subscription.Id);
        }

        state.SubscriptionId = subscription.Id;
        if (string.Equals(subscription.Status, "canceled", StringComparison.Ordinal) ||
            string.Equals(subscription.Status, "incomplete_expired", StringComparison.Ordinal))
        {
            return Reconciliation(state, BillingEvidenceStatus.Canceled, failureCode: null, subscriptionId: subscription.Id);
        }

        state.InvoiceId = subscription.LatestInvoiceId ?? subscription.LatestInvoice?.Id;
        return string.IsNullOrWhiteSpace(state.InvoiceId) ||
               string.Equals(subscription.Status, "incomplete", StringComparison.Ordinal)
            ? Reconciliation(state, BillingEvidenceStatus.Pending, failureCode: null, subscriptionId: subscription.Id)
            : null;
    }

    private async Task<BillingReconciliation?> LoadInvoiceAsync(
        ReconcileState state,
        CancellationToken cancellationToken)
    {
        var invoice = await GetInvoiceAsync(state.InvoiceId!, cancellationToken).ConfigureAwait(false);
        if (invoice is null)
        {
            return Reconciliation(state, BillingEvidenceStatus.Unavailable, BillingFailureCodes.ProviderUnavailable, invoiceId: state.InvoiceId);
        }

        var bindingFailure = VerifyInvoiceBinding(state, invoice);
        if (bindingFailure is not null)
        {
            return Reconciliation(state, BillingEvidenceStatus.Mismatch, bindingFailure, invoiceId: invoice.Id);
        }

        if (!IsSettledInvoice(invoice))
        {
            // A new renewal invoice stays open while the previous paid invoice still
            // funds the current window. Verify the stored funding invoice explicitly,
            // including a reversal of its payment, before reporting the renewal pending.
            return await LoadStoredInvoiceAsync(state, invoice, cancellationToken).ConfigureAwait(false);
        }

        var settled = SettleInvoice(state, invoice);
        if (settled is not null)
        {
            return settled;
        }

        // A settled renewal can start in the future while the invoice that funds
        // today has been reversed. Re-check the stored funding invoice before the
        // pending future period can leave the old paid proof in place.
        var storedInvoiceId = NormalizeOptional(state.Order.ProviderInvoiceId);
        return state.PeriodStart > state.Now
            && storedInvoiceId is not null
            && !string.Equals(storedInvoiceId, invoice.Id, StringComparison.Ordinal)
                ? await LoadStoredInvoiceAsync(state, invoice, cancellationToken).ConfigureAwait(false)
                : null;
    }

    private async Task<BillingReconciliation?> LoadStoredInvoiceAsync(
        ReconcileState state,
        Invoice latestInvoice,
        CancellationToken cancellationToken)
    {
        state.HasOpenRenewal = !IsTerminalInvoice(latestInvoice);
        var storedInvoiceId = NormalizeOptional(state.Order.ProviderInvoiceId);
        if (storedInvoiceId is null || string.Equals(storedInvoiceId, latestInvoice.Id, StringComparison.Ordinal))
        {
            return Reconciliation(
                state,
                UnsettledInvoiceStatus(latestInvoice),
                failureCode: null,
                invoiceId: latestInvoice.Id);
        }

        var storedInvoice = await GetInvoiceAsync(storedInvoiceId, cancellationToken).ConfigureAwait(false);
        if (storedInvoice is null)
        {
            return Reconciliation(state, BillingEvidenceStatus.Unavailable, BillingFailureCodes.ProviderUnavailable, invoiceId: storedInvoiceId);
        }

        var bindingFailure = VerifyInvoiceBinding(state, storedInvoice);
        return (bindingFailure, IsSettledInvoice(storedInvoice)) switch
        {
            (not null, _) => Reconciliation(state, BillingEvidenceStatus.Mismatch, bindingFailure, invoiceId: storedInvoice.Id),
            (null, false) => Reconciliation(
                state,
                UnsettledInvoiceStatus(storedInvoice),
                failureCode: null,
                invoiceId: storedInvoice.Id),
            (null, true) => SettleInvoice(state, storedInvoice),
        };
    }

    private BillingReconciliation? SettleInvoice(ReconcileState state, Invoice invoice)
    {
        state.Invoice = invoice;
        state.InvoiceId = invoice.Id;
        if (invoice.AmountPaid != state.ExpectedTotal)
        {
            return Reconciliation(state, BillingEvidenceStatus.Mismatch, BillingFailureCodes.AmountMismatch, invoiceId: invoice.Id);
        }

        var periodFailure = TryResolveInvoicePeriod(
            invoice,
            state.Order,
            state.SubscriptionId!,
            state.Currency,
            out var periodStart,
            out var periodEnd);
        if (periodFailure is not null)
        {
            return Reconciliation(state, BillingEvidenceStatus.Mismatch, periodFailure, invoiceId: invoice.Id);
        }

        state.PeriodStart = periodStart;
        state.PeriodEnd = periodEnd;
        state.AmountPaid = invoice.AmountPaid;
        return null;
    }

    private async Task<BillingReconciliation?> LoadFundingAsync(
        ReconcileState state,
        CancellationToken cancellationToken)
    {
        var invoice = state.Invoice!;
        var lookup = await FindFundingReferenceAsync(invoice, cancellationToken).ConfigureAwait(false);
        return lookup switch
        {
            { Unavailable: true } => FundingUnavailable(state, invoice),
            { FailureCode: { } failure } => FundingMismatch(state, invoice, failure),
            { Funding.PaymentIntentId: { } paymentIntentId } =>
                await LoadPaymentIntentFundingAsync(state, invoice, paymentIntentId, cancellationToken).ConfigureAwait(false),
            _ => await LoadDirectChargeFundingAsync(state, invoice, lookup.Funding.ChargeId!, cancellationToken).ConfigureAwait(false),
        };
    }

    private async Task<BillingReconciliation?> LoadPaymentIntentFundingAsync(
        ReconcileState state,
        Invoice invoice,
        string paymentIntentId,
        CancellationToken cancellationToken)
    {
        var paymentIntent = await GetPaymentIntentAsync(paymentIntentId, cancellationToken).ConfigureAwait(false);
        if (paymentIntent is null)
        {
            return FundingUnavailable(state, invoice, paymentIntentId: paymentIntentId);
        }

        var intentFailure = VerifyPaymentIntent(paymentIntent, invoice, state);
        if (intentFailure is not null)
        {
            return FundingMismatch(state, invoice, intentFailure, paymentIntentId: paymentIntent.Id);
        }

        var latestChargeId = NormalizeOptional(paymentIntent.LatestChargeId) ??
                             NormalizeOptional(paymentIntent.LatestCharge?.Id);
        if (latestChargeId is null)
        {
            return FundingMismatch(
                state,
                invoice,
                BillingFailureCodes.BindingMismatch,
                paymentIntentId: paymentIntent.Id);
        }

        var charge = await GetChargeAsync(latestChargeId, cancellationToken).ConfigureAwait(false);
        if (charge is null)
        {
            return FundingUnavailable(
                state,
                invoice,
                chargeId: latestChargeId,
                paymentIntentId: paymentIntent.Id);
        }

        if (!string.Equals(charge.PaymentIntentId, paymentIntent.Id, StringComparison.Ordinal))
        {
            return FundingMismatch(
                state,
                invoice,
                BillingFailureCodes.BindingMismatch,
                chargeId: charge.Id,
                paymentIntentId: paymentIntent.Id);
        }

        state.PaymentIntentId = paymentIntent.Id;
        return VerifyFundingCharge(state, invoice, charge);
    }

    private async Task<BillingReconciliation?> LoadDirectChargeFundingAsync(
        ReconcileState state,
        Invoice invoice,
        string chargeId,
        CancellationToken cancellationToken)
    {
        var charge = await GetChargeAsync(chargeId, cancellationToken).ConfigureAwait(false);
        if (charge is null)
        {
            return FundingUnavailable(state, invoice, chargeId: chargeId);
        }

        state.PaymentIntentId = charge.PaymentIntentId;
        return VerifyFundingCharge(state, invoice, charge);
    }

    private BillingReconciliation FundingUnavailable(
        ReconcileState state,
        Invoice invoice,
        string? chargeId = null,
        string? paymentIntentId = null) =>
        Reconciliation(
            state,
            BillingEvidenceStatus.Unavailable,
            BillingFailureCodes.ProviderUnavailable,
            invoiceId: invoice.Id,
            chargeId: chargeId,
            paymentIntentId: paymentIntentId);

    private BillingReconciliation FundingMismatch(
        ReconcileState state,
        Invoice invoice,
        string failureCode,
        string? chargeId = null,
        string? paymentIntentId = null) =>
        Reconciliation(
            state,
            BillingEvidenceStatus.Mismatch,
            failureCode,
            invoiceId: invoice.Id,
            chargeId: chargeId,
            paymentIntentId: paymentIntentId);

    private BillingReconciliation? VerifyFundingCharge(ReconcileState state, Invoice invoice, Charge charge)
    {
        state.Charge = charge;
        state.ChargeId = charge.Id;
        var failure = (charge.Livemode == IsLive(state.Mode) && charge.Paid,
            string.Equals(NormalizeCurrency(charge.Currency), state.Currency, StringComparison.Ordinal),
            charge.Amount == invoice.AmountPaid) switch
        {
            (false, _, _) => BillingFailureCodes.BindingMismatch,
            (true, false, _) => BillingFailureCodes.CurrencyMismatch,
            (true, true, false) => BillingFailureCodes.AmountMismatch,
            _ => null,
        };
        return failure switch
        {
            not null => Reconciliation(
                state,
                BillingEvidenceStatus.Mismatch,
                failure,
                chargeId: charge.Id,
                paymentIntentId: state.PaymentIntentId),
            _ when charge.AmountRefunded > 0 || charge.Refunded => Reconciliation(
                state,
                BillingEvidenceStatus.Refunded,
                failureCode: null,
                chargeId: charge.Id,
                paymentIntentId: state.PaymentIntentId),
            _ => null,
        };
    }

    private async Task<BillingReconciliation> EvaluateAsync(
        ReconcileState state,
        CancellationToken cancellationToken)
    {
        var dispute = state.Charge!.Disputed
            ? await LoadDisputeEvidenceAsync(state.ChargeId!, cancellationToken).ConfigureAwait(false)
            : DisputeEvidence.Resolved;
        if (dispute.IsUnknown)
        {
            return Reconciliation(state, BillingEvidenceStatus.Unavailable, BillingFailureCodes.ProviderUnavailable);
        }

        if (dispute.IsLost)
        {
            // A lost dispute reversed the funding. Withdraw paid proof instead of
            // reporting the charge as current just because the period end is future.
            return Reconciliation(
                state,
                BillingEvidenceStatus.Refunded,
                failureCode: null,
                chargeId: state.ChargeId,
                paymentIntentId: state.PaymentIntentId);
        }

        if (dispute.IsActive)
        {
            return Reconciliation(
                state,
                BillingEvidenceStatus.Disputed,
                failureCode: null,
                chargeId: state.ChargeId,
                paymentIntentId: state.PaymentIntentId);
        }

        // Paid proof must cover the decision instant itself: a settled invoice
        // whose paid period starts in the future does not fund the current window.
        var covered = state.PeriodStart <= state.Now && state.Now < state.PeriodEnd;
        var status = covered ? BillingEvidenceStatus.Paid : BillingEvidenceStatus.Pending;
        return Reconciliation(state, status, failureCode: null, chargeId: state.ChargeId, paymentIntentId: state.PaymentIntentId);
    }

    private BillingReconciliation Reconciliation(
        DateTimeOffset now,
        BillingEvidenceStatus status,
        BillingProviderMode mode,
        string? failureCode,
        string? sessionId = null,
        string? subscriptionId = null,
        string? invoiceId = null,
        string? chargeId = null,
        string? paymentIntentId = null,
        DateTimeOffset? periodStart = null,
        DateTimeOffset? periodEnd = null,
        long? amountPaid = null,
        string? currency = null)
        => new(
            status,
            mode,
            _accountId,
            sessionId,
            subscriptionId,
            invoiceId,
            chargeId,
            paymentIntentId,
            periodStart,
            periodEnd,
            amountPaid,
            currency,
            now,
            failureCode);

    private BillingReconciliation Reconciliation(
        ReconcileState state,
        BillingEvidenceStatus status,
        string? failureCode,
        string? sessionId = null,
        string? subscriptionId = null,
        string? invoiceId = null,
        string? chargeId = null,
        string? paymentIntentId = null)
    {
        var includePeriod = status is BillingEvidenceStatus.Paid
            or BillingEvidenceStatus.Refunded
            or BillingEvidenceStatus.Disputed
            or BillingEvidenceStatus.Pending;
        var result = Reconciliation(
            state.Now,
            status,
            state.Mode,
            failureCode,
            sessionId ?? state.SessionId,
            subscriptionId ?? state.SubscriptionId,
            invoiceId ?? state.InvoiceId,
            chargeId ?? state.ChargeId,
            paymentIntentId ?? state.PaymentIntentId,
            includePeriod ? state.PeriodStart : null,
            includePeriod ? state.PeriodEnd : null,
            includePeriod ? state.AmountPaid : null,
            state.Currency);
        return result with
        {
            HasOpenRenewal = state.HasOpenRenewal,
        };
    }

    private Event? VerifyWebhookEvent(string rawBody, string signatureHeader)
    {
        if (string.IsNullOrWhiteSpace(rawBody) || string.IsNullOrWhiteSpace(signatureHeader))
        {
            return null;
        }

        var webhookSecret = NormalizeOptional(_options.WebhookSecret);
        if (_mode is not { } mode || _accountId is null || webhookSecret is null)
        {
            return null;
        }

        Event providerEvent;
        try
        {
            providerEvent = EventUtility.ConstructEvent(
                rawBody,
                signatureHeader,
                webhookSecret,
                _options.WebhookToleranceSeconds,
                throwOnApiVersionMismatch: false);
        }
        catch (StripeException)
        {
            return null;
        }

        return string.IsNullOrWhiteSpace(providerEvent.Id) ||
               providerEvent.Livemode != IsLive(mode) ||
               (!string.IsNullOrWhiteSpace(providerEvent.Account) &&
                !string.Equals(providerEvent.Account, _accountId, StringComparison.Ordinal))
            ? null
            : providerEvent;
    }

    private BillingNotice MapNotice(Event providerEvent)
    {
        Guid? orderId = null;
        string? sessionId = null;
        string? subscriptionId = null;
        string? invoiceId = null;
        string? chargeId = null;
        string? paymentIntentId = null;
        string? disputeId = null;

        var target = providerEvent.Data?.Object;
        if (target is Session session)
        {
            sessionId = session.Id;
            subscriptionId = session.SubscriptionId;
            orderId = ParseOrderId(session.Metadata) ?? ParseOrderIdFromText(session.ClientReferenceId);
        }
        else if (target is Invoice invoice)
        {
            invoiceId = invoice.Id;
            subscriptionId = invoice.Parent?.SubscriptionDetails?.SubscriptionId;
            orderId = ParseOrderId(invoice.Parent?.SubscriptionDetails?.Metadata) ?? ParseOrderId(invoice.Metadata);
        }
        else if (target is Subscription subscription)
        {
            subscriptionId = subscription.Id;
            orderId = ParseOrderId(subscription.Metadata);
        }
        else if (target is Charge charge)
        {
            chargeId = charge.Id;
            paymentIntentId = charge.PaymentIntentId;
            orderId = ParseOrderId(charge.Metadata);
        }
        else if (target is Refund refund)
        {
            chargeId = refund.ChargeId;
            paymentIntentId = refund.PaymentIntentId;
            orderId = ParseOrderId(refund.Metadata);
        }
        else if (target is Dispute dispute)
        {
            disputeId = dispute.Id;
            chargeId = dispute.ChargeId;
            paymentIntentId = dispute.PaymentIntentId;
            orderId = ParseOrderId(dispute.Metadata);
        }

        return new BillingNotice(
            providerEvent.Id,
            providerEvent.Type,
            AsUtc(providerEvent.Created),
            _mode!.Value,
            NormalizeOptional(providerEvent.Account) ?? _accountId,
            orderId,
            sessionId,
            subscriptionId,
            invoiceId,
            chargeId,
            paymentIntentId,
            disputeId);
    }

    private readonly record struct AccountEvidence(string? AccountId, string? FailureCode);

    private readonly record struct FundingReference(string? ChargeId, string? PaymentIntentId);

    private readonly record struct DisputeEvidence(bool IsActive, bool IsLost, bool IsUnknown)
    {
        public static DisputeEvidence Resolved => new(IsActive: false, IsLost: false, IsUnknown: false);

        public static DisputeEvidence Active => new(IsActive: true, IsLost: false, IsUnknown: false);

        public static DisputeEvidence Lost => new(IsActive: false, IsLost: true, IsUnknown: false);

        public static DisputeEvidence Unknown => new(IsActive: false, IsLost: false, IsUnknown: true);
    }

    private sealed record FundingLookup(string? FailureCode, FundingReference Funding, bool Unavailable)
    {
        public static FundingLookup Found(FundingReference funding)
            => new(FailureCode: null, funding, Unavailable: false);

        public static FundingLookup Mismatch()
            => new(BillingFailureCodes.BindingMismatch, default, Unavailable: false);

        public static FundingLookup ProviderUnavailable()
            => new(BillingFailureCodes.ProviderUnavailable, default, Unavailable: true);
    }

    private sealed record ClientSettings(string ApiKey, string ApiBase);

    private sealed record ListAttempt(StripeList<Session>? Sessions, string? FailureCode, bool Retryable)
    {
        public static ListAttempt Success(StripeList<Session> sessions)
            => new(sessions, FailureCode: null, Retryable: false);

        public static ListAttempt Failure(string failureCode, bool retryable)
            => new(Sessions: null, FailureCode: failureCode, Retryable: retryable);
    }

    private sealed record SearchAttempt(StripeSearchResult<Subscription>? Results, string? FailureCode, bool Retryable)
    {
        public static SearchAttempt Success(StripeSearchResult<Subscription> results)
            => new(results, FailureCode: null, Retryable: false);

        public static SearchAttempt Failure(string failureCode, bool retryable)
            => new(Results: null, FailureCode: failureCode, Retryable: retryable);
    }

    private sealed record CreateAttempt(Session? Session, string? FailureCode, bool Retryable, bool ReplayForbidden);

    private sealed class ReconcileState(
        BillingOrder order,
        BillingProviderMode mode,
        DateTimeOffset now,
        string currency,
        long expectedTotal)
    {
        public BillingOrder Order { get; } = order;

        public BillingProviderMode Mode { get; } = mode;

        public DateTimeOffset Now { get; } = now;

        public string Currency { get; } = currency;

        public long ExpectedTotal { get; } = expectedTotal;

        public Invoice? Invoice { get; set; }

        public Charge? Charge { get; set; }

        public string? SessionId { get; set; }

        public string? SubscriptionId { get; set; }

        public string? InvoiceId { get; set; }

        public bool HasOpenRenewal { get; set; }

        public string? ChargeId { get; set; }

        public string? PaymentIntentId { get; set; }

        public DateTimeOffset? PeriodStart { get; set; }

        public DateTimeOffset? PeriodEnd { get; set; }

        public long? AmountPaid { get; set; }
    }
}
