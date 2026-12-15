using System.Net;
using Commerce.IntegrationTests.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Shouldly;
using Teck.Cloud.Commerce.Orders.Application.Orders.Billing;
using Teck.Cloud.Commerce.Orders.Application.Orders.Responses;
using Teck.Cloud.Commerce.Orders.Domain.Aggregates.Orders;
using Teck.Cloud.Commerce.Orders.Infrastructure.Clients.Stripe;
using Teck.Cloud.Commerce.Orders.Infrastructure.Work;
using Xunit;

namespace Commerce.IntegrationTests.Tests;

/// <summary>Stripe Billing request and settlement conformance over the real adapter and signed fixture.</summary>
/// <param name="keycloak">The shared disposable identity provider.</param>
[Collection(CommerceIntegrationSuite.Name)]
public sealed class StripeBillingConformanceTests(CommerceKeycloakFixture keycloak)
{
    /// <summary>The signed provider rejects options Stripe forbids in subscription mode.</summary>
    /// <returns>The fixture conformance assertion task.</returns>
    [Fact]
    public async Task ProviderRejectsUnsupportedSubscriptionCheckoutOptions()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var stack = await keycloak.StackAsync(cancellationToken).ConfigureAwait(true);
        using var client = new HttpClient { BaseAddress = stack.Stripe.BaseUrl, Timeout = TimeSpan.FromSeconds(20) };
        await AssertRejectedAsync(client, "payment_intent_data[metadata][orderId]", "payment_intent_data", cancellationToken).ConfigureAwait(true);
        await AssertRejectedAsync(client, "invoice_creation[enabled]", "invoice_creation", cancellationToken).ConfigureAwait(true);
    }

    /// <summary>Subscription Checkout carries only options Stripe accepts in subscription mode.</summary>
    /// <returns>The checkout request assertion task.</returns>
    [Fact]
    public async Task SubscriptionCheckoutSendsOnlySubscriptionSupportedOptions()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var stack = await keycloak.StackAsync(cancellationToken).ConfigureAwait(true);
        var token = (await keycloak.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true)).AccessToken;
        using var customer = new CommerceHttp(stack.CustomerGatewayAddress);
        var checkout = await CommerceFlow.CreatePayableOrderAsync(
            stack,
            customer,
            token,
            CommerceTestConfiguration.SharedOfferId,
            [],
            cancellationToken).ConfigureAwait(true);

        var form = stack.Stripe.LastSessionCreateForm(checkout.OrderId);
        form.ShouldNotBeEmpty();
        form.Keys.ShouldNotContain(key => key.StartsWith("payment_intent_data", StringComparison.Ordinal));
        form.Keys.ShouldNotContain(key => key.StartsWith("invoice_creation", StringComparison.Ordinal));
        form["mode"].ShouldBe("subscription");
        form.ContainsKey("metadata[orderId]").ShouldBeTrue();
        form.ContainsKey("subscription_data[metadata][orderId]").ShouldBeTrue();
        form.ContainsKey("subscription_data[metadata][tenantId]").ShouldBeTrue();
        form.ContainsKey("subscription_data[metadata][subscriptionId]").ShouldBeTrue();
        stack.Stripe.CreateCount(checkout.OrderId).ShouldBe(1);
    }

    /// <summary>A paid invoice funded by a PaymentIntent reconciles through its latest charge.</summary>
    /// <returns>The PaymentIntent settlement assertion task.</returns>
    [Fact]
    public async Task PaymentIntentBackedInvoiceReconcilesToPaid()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var stack = await keycloak.StackAsync(cancellationToken).ConfigureAwait(true);
        var token = (await keycloak.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true)).AccessToken;
        using var customer = new CommerceHttp(stack.CustomerGatewayAddress);
        var checkout = await CommerceFlow.CreatePayableOrderAsync(
            stack,
            customer,
            token,
            CommerceTestConfiguration.SharedOfferId,
            [],
            cancellationToken).ConfigureAwait(true);
        stack.Stripe.UsePaymentIntentBackedPayment(checkout.OrderId);
        var paidThrough = FuturePaidThrough();
        stack.Stripe.MarkPaid(checkout.OrderId, paidThrough);
        await SettleCheckoutAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);

        (await PaymentStatusAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true)).ShouldBe(2);
        (await PaidThroughAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true)).ShouldBe(paidThrough);
        (await ProviderChargeIdAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true))
            .ShouldBe("ch_" + checkout.OrderId.ToString("N"));
        (await ProviderPaymentIntentIdAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true))
            .ShouldBe("pi_" + checkout.OrderId.ToString("N"));
        stack.Stripe.PaymentIntentReadCount(checkout.OrderId).ShouldBeGreaterThan(0);
    }

    /// <summary>A retry after the first attempt's retention must use lookup-only recovery, not a new POST.</summary>
    /// <returns>The bounded first-attempt assertion task.</returns>
    [Fact]
    public async Task FirstAttemptBeyondRetentionDoesNotPostAgain()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var stack = await keycloak.StackAsync(cancellationToken).ConfigureAwait(true);
        var token = (await keycloak.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true)).AccessToken;
        using var customer = new CommerceHttp(stack.CustomerGatewayAddress);
        var checkout = await CommerceFlow.CreatePayableOrderAsync(
            stack,
            customer,
            token,
            CommerceTestConfiguration.SharedOfferId,
            [],
            cancellationToken).ConfigureAwait(true);
        var tenant = keycloak.CustomerA.TenantId.ToString("D");
        await using var dataSource = NpgsqlDataSource.Create(stack.Postgres.Orders.ConnectionString);
        var facts = await new OrderWorkStore(dataSource).LoadAsync(tenant, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        _ = facts.ShouldNotBeNull();
        var now = DateTimeOffset.UtcNow;
        var billingOrder = new BillingOrder(
            Guid.Parse(facts.TenantId),
            facts.OrderId,
            facts.SubscriptionId,
            facts.OfferId,
            facts.Tier == (int)Teck.Cloud.Commerce.Orders.Domain.Common.Tier.Dedicated ? "dedicated" : "shared",
            PriceSnapshot.Decode(facts.VerifiedPriceSnapshot),
            CheckoutSessionId: null,
            ProviderSubscriptionId: null,
            RequestedAt: now.AddHours(-25),
            ProviderInvoiceId: facts.ProviderInvoiceId,
            PaidThrough: facts.PaidThrough)
        {
            AttemptedAt = now.AddHours(-25),
        };
        var scope = stack.Orders.Application.Services.CreateAsyncScope();
        await using var scopeLifetime = scope.ConfigureAwait(true);
        var billing = scope.ServiceProvider.GetRequiredService<ICommerceBilling>();

        var recovered = await billing.CreateAsync(billingOrder, cancellationToken).ConfigureAwait(true);

        recovered.ProviderSessionId.ShouldBe(stack.Stripe.State(checkout.OrderId).SessionId);
        stack.Stripe.SessionCreateAttemptCount(checkout.OrderId).ShouldBe(1);
    }

    /// <summary>A transient 409 conflict is retried once through the same idempotency key inside the deadline.</summary>
    /// <returns>The conflict retry assertion task.</returns>
    [Fact]
    public async Task ProviderConflictRetriesOnceInsideTheDurableDeadline()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var stack = await keycloak.StackAsync(cancellationToken).ConfigureAwait(true);
        var token = (await keycloak.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true)).AccessToken;
        using var customer = new CommerceHttp(stack.CustomerGatewayAddress);
        var checkout = await CommerceFlow.CreatePayableOrderAsync(
            stack,
            customer,
            token,
            CommerceTestConfiguration.SharedOfferId,
            [],
            cancellationToken).ConfigureAwait(true);
        var billingOrder = await LoadBillingOrderAsync(
            stack,
            keycloak.CustomerA.TenantId,
            checkout.OrderId,
            cancellationToken).ConfigureAwait(true);
        var now = DateTimeOffset.UtcNow;
        var candidate = billingOrder with
        {
            CheckoutSessionId = null,
            ProviderSubscriptionId = null,
            AttemptedAt = now,
        };
        var scope = stack.Orders.Application.Services.CreateAsyncScope();
        await using var scopeLifetime = scope.ConfigureAwait(true);
        var billing = scope.ServiceProvider.GetRequiredService<ICommerceBilling>();
        stack.Stripe.FailNextSessionCreate(checkout.OrderId, statusCode: 409);

        var created = await billing.CreateAsync(candidate, cancellationToken).ConfigureAwait(true);

        created.Status.ShouldBe(BillingCheckoutStatus.Created);
        created.ProviderSessionId.ShouldBe(stack.Stripe.State(checkout.OrderId).SessionId);
        stack.Stripe.SessionCreateAttemptCount(checkout.OrderId).ShouldBe(3);
        stack.Stripe.CreateCount(checkout.OrderId).ShouldBe(1);

        // The retry must replay the exact same create; a fresh or empty key
        // would let the provider create a second session.
        var idempotencyKeys = stack.Stripe.SessionCreateIdempotencyKeys(checkout.OrderId);
        idempotencyKeys.Count.ShouldBe(3);
        idempotencyKeys.ShouldAllBe(key => !string.IsNullOrEmpty(key));
        idempotencyKeys.Distinct(StringComparer.Ordinal).Count().ShouldBe(1);
    }

    /// <summary>An unhinted server error status at or above 500 is retried once, matching Stripe.NET.</summary>
    /// <returns>The unhinted server-error retry assertion task.</returns>
    [Fact]
    public async Task UnhintedServerErrorRetriesOnce()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var stack = await keycloak.StackAsync(cancellationToken).ConfigureAwait(true);
        var token = (await keycloak.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true)).AccessToken;
        using var customer = new CommerceHttp(stack.CustomerGatewayAddress);
        var checkout = await CommerceFlow.CreatePayableOrderAsync(
            stack,
            customer,
            token,
            CommerceTestConfiguration.SharedOfferId,
            [],
            cancellationToken).ConfigureAwait(true);
        var billingOrder = await LoadBillingOrderAsync(
            stack,
            keycloak.CustomerA.TenantId,
            checkout.OrderId,
            cancellationToken).ConfigureAwait(true);
        var now = DateTimeOffset.UtcNow;
        var candidate = billingOrder with
        {
            CheckoutSessionId = null,
            ProviderSubscriptionId = null,
            AttemptedAt = now,
        };
        var scope = stack.Orders.Application.Services.CreateAsyncScope();
        await using var scopeLifetime = scope.ConfigureAwait(true);
        var billing = scope.ServiceProvider.GetRequiredService<ICommerceBilling>();

        // 501 is outside the classic ambiguity list but is still a server
        // error, so the SDK's unhinted policy retries it once.
        stack.Stripe.FailNextSessionCreate(checkout.OrderId, statusCode: 501);

        var created = await billing.CreateAsync(candidate, cancellationToken).ConfigureAwait(true);

        created.Status.ShouldBe(BillingCheckoutStatus.Created);
        created.ProviderSessionId.ShouldBe(stack.Stripe.State(checkout.OrderId).SessionId);
        created.ReplayForbidden.ShouldBeFalse();
        stack.Stripe.SessionCreateAttemptCount(checkout.OrderId).ShouldBe(3);
        stack.Stripe.CreateCount(checkout.OrderId).ShouldBe(1);
    }

    /// <summary>An explicit Stripe-Should-Retry false suppresses the single inside-deadline retry and forbids replay.</summary>
    /// <returns>The provider no-retry guidance assertion task.</returns>
    [Fact]
    public async Task ProviderNoRetryGuidanceSuppressesTheCreateRetry()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var stack = await keycloak.StackAsync(cancellationToken).ConfigureAwait(true);
        var token = (await keycloak.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true)).AccessToken;
        using var customer = new CommerceHttp(stack.CustomerGatewayAddress);
        var checkout = await CommerceFlow.CreatePayableOrderAsync(
            stack,
            customer,
            token,
            CommerceTestConfiguration.SharedOfferId,
            [],
            cancellationToken).ConfigureAwait(true);
        var billingOrder = await LoadBillingOrderAsync(
            stack,
            keycloak.CustomerA.TenantId,
            checkout.OrderId,
            cancellationToken).ConfigureAwait(true);
        var now = DateTimeOffset.UtcNow;
        var candidate = billingOrder with
        {
            CheckoutSessionId = null,
            ProviderSubscriptionId = null,
            AttemptedAt = now,
        };
        var scope = stack.Orders.Application.Services.CreateAsyncScope();
        await using var scopeLifetime = scope.ConfigureAwait(true);
        var billing = scope.ServiceProvider.GetRequiredService<ICommerceBilling>();
        stack.Stripe.FailNextSessionCreate(checkout.OrderId, statusCode: 503, shouldRetry: false);

        var result = await billing.CreateAsync(candidate, cancellationToken).ConfigureAwait(true);

        result.Status.ShouldBe(BillingCheckoutStatus.Unavailable);
        result.FailureCode.ShouldBe(BillingFailureCodes.ProviderReplayForbidden);
        result.ReplayForbidden.ShouldBeTrue();

        // The original order flow plus the one vetoed create; the retry was suppressed.
        stack.Stripe.SessionCreateAttemptCount(checkout.OrderId).ShouldBe(2);
        stack.Stripe.CreateCount(checkout.OrderId).ShouldBe(1);
    }

    /// <summary>A paid invoice-payment amount that was not fully applied to the invoice never proves payment.</summary>
    /// <returns>The invoice allocation assertion task.</returns>
    [Fact]
    public async Task InvoicePaymentAllocationMustMatchSettledInvoice()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var stack = await keycloak.StackAsync(cancellationToken).ConfigureAwait(true);
        var token = (await keycloak.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true)).AccessToken;
        using var customer = new CommerceHttp(stack.CustomerGatewayAddress);
        var checkout = await CommerceFlow.CreatePayableOrderAsync(
            stack,
            customer,
            token,
            CommerceTestConfiguration.SharedOfferId,
            [],
            cancellationToken).ConfigureAwait(true);
        stack.Stripe.MarkPaid(checkout.OrderId, FuturePaidThrough());
        stack.Stripe.SetInvoicePaymentAmountMinor(checkout.OrderId, checkout.TotalMinor - 1);

        var tenant = keycloak.CustomerA.TenantId.ToString("D");
        await using var dataSource = NpgsqlDataSource.Create(stack.Postgres.Orders.ConnectionString);
        var facts = await new OrderWorkStore(dataSource).LoadAsync(tenant, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        _ = facts.ShouldNotBeNull();
        var billingOrder = new BillingOrder(
            Guid.Parse(facts.TenantId),
            facts.OrderId,
            facts.SubscriptionId,
            facts.OfferId,
            facts.Tier == (int)Teck.Cloud.Commerce.Orders.Domain.Common.Tier.Dedicated ? "dedicated" : "shared",
            PriceSnapshot.Decode(facts.VerifiedPriceSnapshot),
            facts.SessionId,
            facts.ProviderSubscriptionId,
            facts.CheckoutRequestedAt,
            facts.ProviderInvoiceId,
            facts.PaidThrough)
        {
            AttemptedAt = facts.LastCheckoutAttemptAt,
        };
        var scope = stack.Orders.Application.Services.CreateAsyncScope();
        await using var scopeLifetime = scope.ConfigureAwait(true);
        var billing = scope.ServiceProvider.GetRequiredService<ICommerceBilling>();

        var reconciliation = await billing.ReconcileAsync(billingOrder, cancellationToken).ConfigureAwait(true);

        reconciliation.Status.ShouldBe(BillingEvidenceStatus.Mismatch);
        reconciliation.FailureCode.ShouldBe(BillingFailureCodes.BindingMismatch);
        (await PaymentStatusAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true)).ShouldBe(1);
    }

    /// <summary>The effective account must match the configured account before any evidence is authoritative.</summary>
    /// <returns>The effective-account assertion task.</returns>
    [Fact]
    public async Task EffectiveAccountMismatchFailsClosed()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var stack = await keycloak.StackAsync(cancellationToken).ConfigureAwait(true);
        var token = (await keycloak.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true)).AccessToken;
        using var customer = new CommerceHttp(stack.CustomerGatewayAddress);
        var checkout = await CommerceFlow.CreatePayableOrderAsync(
            stack,
            customer,
            token,
            CommerceTestConfiguration.SharedOfferId,
            [],
            cancellationToken).ConfigureAwait(true);
        var tenant = keycloak.CustomerA.TenantId.ToString("D");
        await using var dataSource = NpgsqlDataSource.Create(stack.Postgres.Orders.ConnectionString);
        var facts = await new OrderWorkStore(dataSource).LoadAsync(tenant, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        _ = facts.ShouldNotBeNull();
        var billingOrder = new BillingOrder(
            Guid.Parse(facts.TenantId),
            facts.OrderId,
            facts.SubscriptionId,
            facts.OfferId,
            facts.Tier == (int)Teck.Cloud.Commerce.Orders.Domain.Common.Tier.Dedicated ? "dedicated" : "shared",
            PriceSnapshot.Decode(facts.VerifiedPriceSnapshot),
            facts.SessionId,
            facts.ProviderSubscriptionId,
            facts.CheckoutRequestedAt,
            facts.ProviderInvoiceId,
            facts.PaidThrough)
        {
            AttemptedAt = facts.LastCheckoutAttemptAt,
        };
        var scope = stack.Orders.Application.Services.CreateAsyncScope();
        await using var scopeLifetime = scope.ConfigureAwait(true);
        var billing = scope.ServiceProvider.GetRequiredService<ICommerceBilling>();
        stack.Stripe.SetEffectiveAccountId("acct_other_fixture");
        try
        {
            var reconciliation = await billing.ReconcileAsync(billingOrder, cancellationToken).ConfigureAwait(true);
            reconciliation.Status.ShouldBe(BillingEvidenceStatus.Unavailable);
            reconciliation.FailureCode.ShouldBe(BillingFailureCodes.ProviderAccountMismatch);
            reconciliation.AccountId.ShouldBeNull();
            (await PaymentStatusAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true)).ShouldBe(1);
        }
        finally
        {
            stack.Stripe.SetEffectiveAccountId(StripeProviderFixture.AccountId);
        }
    }

    /// <summary>A first provider attempt after a long-pending order still uses same-key create recovery.</summary>
    /// <returns>The durable attempt retention assertion task.</returns>
    [Fact]
    public async Task DurableAttemptAnchorPreservesSameKeyCreateRecovery()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var stack = await keycloak.StackAsync(cancellationToken).ConfigureAwait(true);
        var token = (await keycloak.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true)).AccessToken;
        using var customer = new CommerceHttp(stack.CustomerGatewayAddress);
        var checkout = await CommerceFlow.CreatePayableOrderAsync(
            stack,
            customer,
            token,
            CommerceTestConfiguration.SharedOfferId,
            [],
            cancellationToken).ConfigureAwait(true);
        var tenant = keycloak.CustomerA.TenantId.ToString("D");
        await using var dataSource = NpgsqlDataSource.Create(stack.Postgres.Orders.ConnectionString);
        var facts = await new OrderWorkStore(dataSource).LoadAsync(tenant, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        _ = facts.ShouldNotBeNull();
        var now = DateTimeOffset.UtcNow;
        var firstAttemptAt = now;
        var billingOrder = new BillingOrder(
            Guid.Parse(facts.TenantId),
            facts.OrderId,
            facts.SubscriptionId,
            facts.OfferId,
            facts.Tier == (int)Teck.Cloud.Commerce.Orders.Domain.Common.Tier.Dedicated ? "dedicated" : "shared",
            PriceSnapshot.Decode(facts.VerifiedPriceSnapshot),
            CheckoutSessionId: null,
            ProviderSubscriptionId: null,
            RequestedAt: now.AddHours(-25),
            ProviderInvoiceId: facts.ProviderInvoiceId,
            PaidThrough: facts.PaidThrough)
        {
            AttemptedAt = firstAttemptAt,
        };
        var scope = stack.Orders.Application.Services.CreateAsyncScope();
        await using var scopeLifetime = scope.ConfigureAwait(true);
        var billing = scope.ServiceProvider.GetRequiredService<ICommerceBilling>();

        var created = await billing.CreateAsync(billingOrder, cancellationToken).ConfigureAwait(true);

        created.ProviderSessionId.ShouldBe(stack.Stripe.State(checkout.OrderId).SessionId);
        stack.Stripe.SessionCreateAttemptCount(checkout.OrderId).ShouldBe(2);
    }

    /// <summary>A create that would fall inside the safety margin is never sent; lookup adopts the existing session.</summary>
    /// <returns>The deadline-boundary assertion task.</returns>
    [Fact]
    public async Task CreateInsideSafetyMarginSendsNoCreateAndLookupAdoptsSession()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var stack = await keycloak.StackAsync(cancellationToken).ConfigureAwait(true);
        var token = (await keycloak.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true)).AccessToken;
        using var customer = new CommerceHttp(stack.CustomerGatewayAddress);
        var checkout = await CommerceFlow.CreatePayableOrderAsync(
            stack,
            customer,
            token,
            CommerceTestConfiguration.SharedOfferId,
            [],
            cancellationToken).ConfigureAwait(true);
        var boundSession = stack.Stripe.State(checkout.OrderId).SessionId;

        // Fix the provider creation instant in a past window owned only by this
        // order so the lookup scan cannot depend on unrelated fixture sessions.
        var created = DateTimeOffset.UtcNow.AddDays(-20);
        stack.Stripe.SetSessionCreated(checkout.OrderId, created);
        var billingOrder = await LoadBillingOrderAsync(stack, keycloak.CustomerA.TenantId, checkout.OrderId, cancellationToken)
            .ConfigureAwait(true);
        var now = DateTimeOffset.UtcNow;
        var clock = new FixedTimeProvider(now);
        await using var provider = BuildBillingProvider(stack, clock);
        var billing = provider.GetRequiredService<ICommerceBilling>();
        var candidate = billingOrder with
        {
            CheckoutSessionId = null,
            ProviderSubscriptionId = null,

            // The send would leave less than the safety margin of same-key
            // replay time, so it must never be issued.
            AttemptedAt = now.AddHours(-Order.DefaultCheckoutAmbiguityHours)
                .Add(BillingFailureCodes.CreateSafetyMargin)
                .AddSeconds(-1),
            CheckoutRecovery = new CheckoutRecoveryState(
                created.AddHours(-1),
                created.AddHours(1),
                Cursor: null,
                CandidateSessionId: null,
                CandidateSubscriptionId: null),
        };

        var recovered = await billing.CreateAsync(candidate, cancellationToken).ConfigureAwait(true);

        recovered.Status.ShouldBe(BillingCheckoutStatus.Created);
        recovered.ProviderSessionId.ShouldBe(boundSession);
        recovered.FailureCode.ShouldBeNull();
        stack.Stripe.CreateCount(checkout.OrderId).ShouldBe(1);
        stack.Stripe.SessionCreateAttemptCount(checkout.OrderId).ShouldBe(1);
    }

    /// <summary>A transient first create whose response passes the deadline is resolved by lookup, never by a second create.</summary>
    /// <returns>The mid-send deadline assertion task.</returns>
    [Fact]
    public async Task CreateDeadlineExpiringAfterFirstSendNeverSendsTheRetry()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var stack = await keycloak.StackAsync(cancellationToken).ConfigureAwait(true);
        var token = (await keycloak.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true)).AccessToken;
        using var customer = new CommerceHttp(stack.CustomerGatewayAddress);
        var checkout = await CommerceFlow.CreatePayableOrderAsync(
            stack,
            customer,
            token,
            CommerceTestConfiguration.SharedOfferId,
            [],
            cancellationToken).ConfigureAwait(true);
        var boundSession = stack.Stripe.State(checkout.OrderId).SessionId;

        var created = DateTimeOffset.UtcNow.AddDays(-20);
        stack.Stripe.SetSessionCreated(checkout.OrderId, created);
        var billingOrder = await LoadBillingOrderAsync(stack, keycloak.CustomerA.TenantId, checkout.OrderId, cancellationToken)
            .ConfigureAwait(true);
        var start = DateTimeOffset.UtcNow;

        // Exactly the safety margin remains before the durable deadline, so the
        // first send is allowed and any later send would not be.
        var attemptedAt = start.AddHours(-Order.DefaultCheckoutAmbiguityHours)
            .Add(BillingFailureCodes.CreateSafetyMargin);
        var afterSend = attemptedAt.AddHours(Order.DefaultCheckoutAmbiguityHours);
        var clock = new CreateAttemptDeadlineClock(stack.Stripe, checkout.OrderId, start, afterSend);
        await using var provider = BuildBillingProvider(stack, clock);
        var billing = provider.GetRequiredService<ICommerceBilling>();
        var candidate = billingOrder with
        {
            CheckoutSessionId = null,
            ProviderSubscriptionId = null,
            AttemptedAt = attemptedAt,
            CheckoutRecovery = new CheckoutRecoveryState(
                created.AddHours(-1),
                created.AddHours(1),
                Cursor: null,
                CandidateSessionId: null,
                CandidateSubscriptionId: null),
        };
        stack.Stripe.FailNextSessionCreate(checkout.OrderId);

        var recovered = await billing.CreateAsync(candidate, cancellationToken).ConfigureAwait(true);

        recovered.Status.ShouldBe(BillingCheckoutStatus.Created);
        recovered.ProviderSessionId.ShouldBe(boundSession);
        recovered.FailureCode.ShouldBeNull();

        // The original flow plus exactly one failed create; the retry was never sent.
        stack.Stripe.SessionCreateAttemptCount(checkout.OrderId).ShouldBe(2);
        stack.Stripe.CreateCount(checkout.OrderId).ShouldBe(1);
    }

    /// <summary>A durable deadline inside the safety margin blocks the initial send; lookup adopts the session.</summary>
    /// <returns>The short-deadline initial-send assertion task.</returns>
    [Fact]
    public async Task ShorterEffectiveDeadlineBlocksInitialSend()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var stack = await keycloak.StackAsync(cancellationToken).ConfigureAwait(true);
        var token = (await keycloak.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true)).AccessToken;
        using var customer = new CommerceHttp(stack.CustomerGatewayAddress);
        var checkout = await CommerceFlow.CreatePayableOrderAsync(
            stack,
            customer,
            token,
            CommerceTestConfiguration.SharedOfferId,
            [],
            cancellationToken).ConfigureAwait(true);
        var boundSession = stack.Stripe.State(checkout.OrderId).SessionId;

        // Isolate the fixed recovery window to this order's real provider session.
        var created = DateTimeOffset.UtcNow.AddDays(-20);
        stack.Stripe.SetSessionCreated(checkout.OrderId, created);
        var billingOrder = await LoadBillingOrderAsync(stack, keycloak.CustomerA.TenantId, checkout.OrderId, cancellationToken)
            .ConfigureAwait(true);
        var now = DateTimeOffset.UtcNow;
        var clock = new FixedTimeProvider(now);
        await using var provider = BuildBillingProvider(stack, clock);
        var billing = provider.GetRequiredService<ICommerceBilling>();
        var candidate = billingOrder with
        {
            CheckoutSessionId = null,
            ProviderSubscriptionId = null,
            AttemptedAt = now,

            // Less than the safety margin remains inside the durable deadline,
            // so the effective deadline forbids the send entirely.
            CreateDeadline = now.AddMinutes(4),
            CheckoutRecovery = new CheckoutRecoveryState(
                created.AddHours(-1),
                created.AddHours(1),
                Cursor: null,
                CandidateSessionId: null,
                CandidateSubscriptionId: null),
        };

        var recovered = await billing.CreateAsync(candidate, cancellationToken).ConfigureAwait(true);

        recovered.Status.ShouldBe(BillingCheckoutStatus.Created);
        recovered.ProviderSessionId.ShouldBe(boundSession);
        recovered.FailureCode.ShouldBeNull();
        stack.Stripe.CreateCount(checkout.OrderId).ShouldBe(1);
        stack.Stripe.SessionCreateAttemptCount(checkout.OrderId).ShouldBe(1);
    }

    /// <summary>A durable deadline that expires after the first send blocks the retry; lookup adopts the session.</summary>
    /// <returns>The short-deadline retry assertion task.</returns>
    [Fact]
    public async Task ShorterEffectiveDeadlineBlocksRetryAfterFirstSend()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var stack = await keycloak.StackAsync(cancellationToken).ConfigureAwait(true);
        var token = (await keycloak.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true)).AccessToken;
        using var customer = new CommerceHttp(stack.CustomerGatewayAddress);
        var checkout = await CommerceFlow.CreatePayableOrderAsync(
            stack,
            customer,
            token,
            CommerceTestConfiguration.SharedOfferId,
            [],
            cancellationToken).ConfigureAwait(true);
        var boundSession = stack.Stripe.State(checkout.OrderId).SessionId;

        var created = DateTimeOffset.UtcNow.AddDays(-20);
        stack.Stripe.SetSessionCreated(checkout.OrderId, created);
        var billingOrder = await LoadBillingOrderAsync(stack, keycloak.CustomerA.TenantId, checkout.OrderId, cancellationToken)
            .ConfigureAwait(true);
        var now = DateTimeOffset.UtcNow;

        // The first send fits inside the durable deadline; once the provider
        // failure returns, the clock has moved past it.
        var clock = new CreateAttemptDeadlineClock(stack.Stripe, checkout.OrderId, now, now.AddMinutes(11));
        await using var provider = BuildBillingProvider(stack, clock);
        var billing = provider.GetRequiredService<ICommerceBilling>();
        var candidate = billingOrder with
        {
            CheckoutSessionId = null,
            ProviderSubscriptionId = null,
            AttemptedAt = now,
            CreateDeadline = now.AddMinutes(10),
            CheckoutRecovery = new CheckoutRecoveryState(
                created.AddHours(-1),
                created.AddHours(1),
                Cursor: null,
                CandidateSessionId: null,
                CandidateSubscriptionId: null),
        };
        stack.Stripe.FailNextSessionCreate(checkout.OrderId, statusCode: 503);

        var recovered = await billing.CreateAsync(candidate, cancellationToken).ConfigureAwait(true);

        recovered.Status.ShouldBe(BillingCheckoutStatus.Created);
        recovered.ProviderSessionId.ShouldBe(boundSession);
        recovered.FailureCode.ShouldBeNull();
        recovered.ReplayForbidden.ShouldBeFalse();

        // The original flow plus exactly one failed create; the retry was never sent.
        stack.Stripe.SessionCreateAttemptCount(checkout.OrderId).ShouldBe(2);
        stack.Stripe.CreateCount(checkout.OrderId).ShouldBe(1);
    }

    /// <summary>A past claim deadline never turns a possible prior send into a known no-dispatch; lookup adopts.</summary>
    /// <returns>The claim-deadline initial-send assertion task.</returns>
    [Fact]
    public async Task ClaimDispatchDeadlineBlocksInitialSend()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var stack = await keycloak.StackAsync(cancellationToken).ConfigureAwait(true);
        var token = (await keycloak.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true)).AccessToken;
        using var customer = new CommerceHttp(stack.CustomerGatewayAddress);
        var checkout = await CommerceFlow.CreatePayableOrderAsync(
            stack,
            customer,
            token,
            CommerceTestConfiguration.SharedOfferId,
            [],
            cancellationToken).ConfigureAwait(true);
        var boundSession = stack.Stripe.State(checkout.OrderId).SessionId;

        var created = DateTimeOffset.UtcNow.AddDays(-20);
        stack.Stripe.SetSessionCreated(checkout.OrderId, created);
        var billingOrder = await LoadBillingOrderAsync(stack, keycloak.CustomerA.TenantId, checkout.OrderId, cancellationToken)
            .ConfigureAwait(true);
        var now = DateTimeOffset.UtcNow;
        var clock = new FixedTimeProvider(now);
        await using var provider = BuildBillingProvider(stack, clock);
        var billing = provider.GetRequiredService<ICommerceBilling>();
        var candidate = billingOrder with
        {
            CheckoutSessionId = null,
            ProviderSubscriptionId = null,

            // The retention window is closed, so a create may already have
            // escaped. Even though the claim deadline also passed, this attempt
            // must stay lookup-only instead of claiming a known no-dispatch.
            AttemptedAt = now.AddHours(-25),
            DispatchDeadline = now.AddSeconds(-1),
            CheckoutRecovery = new CheckoutRecoveryState(
                created.AddHours(-1),
                created.AddHours(1),
                Cursor: null,
                CandidateSessionId: null,
                CandidateSubscriptionId: null),
        };

        var recovered = await billing.CreateAsync(candidate, cancellationToken).ConfigureAwait(true);

        recovered.Status.ShouldBe(BillingCheckoutStatus.Created);
        recovered.ProviderSessionId.ShouldBe(boundSession);
        recovered.FailureCode.ShouldBeNull();
        stack.Stripe.CreateCount(checkout.OrderId).ShouldBe(1);
        stack.Stripe.SessionCreateAttemptCount(checkout.OrderId).ShouldBe(1);
    }

    /// <summary>A claim deadline that blocks the first send reports no dispatch so a later claim can create.</summary>
    /// <returns>The fresh-checkout retry assertion task.</returns>
    [Fact]
    public async Task BlockedDispatchKeepsFreshCheckoutCreateEligible()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var stack = await keycloak.StackAsync(cancellationToken).ConfigureAwait(true);
        var token = (await keycloak.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true)).AccessToken;
        using var customer = new CommerceHttp(stack.CustomerGatewayAddress);
        var checkout = await CommerceFlow.CreatePayableOrderAsync(
            stack,
            customer,
            token,
            CommerceTestConfiguration.SharedOfferId,
            [],
            cancellationToken).ConfigureAwait(true);

        // A brand-new order id has no provider session at all, so lookup cannot
        // resolve this checkout and only the create path can supply it.
        var newOrderId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var clock = new FixedTimeProvider(now);
        await using var provider = BuildBillingProvider(stack, clock);
        var billing = provider.GetRequiredService<ICommerceBilling>();
        var billingOrder = (await LoadBillingOrderAsync(
            stack,
            keycloak.CustomerA.TenantId,
            checkout.OrderId,
            cancellationToken).ConfigureAwait(true)) with
        {
            OrderId = newOrderId,
            CheckoutSessionId = null,
            ProviderSubscriptionId = null,
            AttemptedAt = now,
            CreateDeadline = now.AddMinutes(20),
            DispatchDeadline = now.AddSeconds(-1),
            CheckoutRecovery = null,
        };

        var blocked = await billing.CreateAsync(billingOrder, cancellationToken).ConfigureAwait(true);

        blocked.Status.ShouldBe(BillingCheckoutStatus.Unavailable);
        blocked.FailureCode.ShouldBe(BillingFailureCodes.CreateNotDispatched);
        blocked.ReplayForbidden.ShouldBeFalse();
        stack.Stripe.SessionCreateAttemptCount(newOrderId).ShouldBe(0);
        stack.Stripe.CreateCount(newOrderId).ShouldBe(0);

        // The blocked claim never dispatched a POST, so a later claim with an
        // open dispatch deadline is still eligible to create the same checkout.
        var created = await billing.CreateAsync(
            billingOrder with { DispatchDeadline = now.AddMinutes(5) },
            cancellationToken).ConfigureAwait(true);

        created.Status.ShouldBe(BillingCheckoutStatus.Created);
        _ = created.ProviderSessionId.ShouldNotBeNull();
        stack.Stripe.SessionCreateAttemptCount(newOrderId).ShouldBe(1);
        stack.Stripe.CreateCount(newOrderId).ShouldBe(1);
    }

    /// <summary>A claim dispatch deadline that passes after the first send blocks the retry; lookup adopts.</summary>
    /// <returns>The claim-deadline retry assertion task.</returns>
    [Fact]
    public async Task ClaimDispatchDeadlineBlocksRetryAfterFirstSend()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var stack = await keycloak.StackAsync(cancellationToken).ConfigureAwait(true);
        var token = (await keycloak.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true)).AccessToken;
        using var customer = new CommerceHttp(stack.CustomerGatewayAddress);
        var checkout = await CommerceFlow.CreatePayableOrderAsync(
            stack,
            customer,
            token,
            CommerceTestConfiguration.SharedOfferId,
            [],
            cancellationToken).ConfigureAwait(true);
        var boundSession = stack.Stripe.State(checkout.OrderId).SessionId;

        var created = DateTimeOffset.UtcNow.AddDays(-20);
        stack.Stripe.SetSessionCreated(checkout.OrderId, created);
        var billingOrder = await LoadBillingOrderAsync(stack, keycloak.CustomerA.TenantId, checkout.OrderId, cancellationToken)
            .ConfigureAwait(true);
        var now = DateTimeOffset.UtcNow;

        // The first send fits before the claim deadline; once the provider
        // failure returns, the claim deadline has passed.
        var clock = new CreateAttemptDeadlineClock(stack.Stripe, checkout.OrderId, now, now.AddMinutes(2));
        await using var provider = BuildBillingProvider(stack, clock);
        var billing = provider.GetRequiredService<ICommerceBilling>();
        var candidate = billingOrder with
        {
            CheckoutSessionId = null,
            ProviderSubscriptionId = null,
            AttemptedAt = now,
            DispatchDeadline = now.AddMinutes(1),
            CheckoutRecovery = new CheckoutRecoveryState(
                created.AddHours(-1),
                created.AddHours(1),
                Cursor: null,
                CandidateSessionId: null,
                CandidateSubscriptionId: null),
        };
        stack.Stripe.FailNextSessionCreate(checkout.OrderId, statusCode: 503);

        var recovered = await billing.CreateAsync(candidate, cancellationToken).ConfigureAwait(true);

        recovered.Status.ShouldBe(BillingCheckoutStatus.Created);
        recovered.ProviderSessionId.ShouldBe(boundSession);
        recovered.FailureCode.ShouldBeNull();
        recovered.ReplayForbidden.ShouldBeFalse();

        // The original flow plus exactly one failed create; the retry was never sent.
        stack.Stripe.SessionCreateAttemptCount(checkout.OrderId).ShouldBe(2);
        stack.Stripe.CreateCount(checkout.OrderId).ShouldBe(1);
    }

    /// <summary>An invoice without inline payments still settles from the explicit payment listing.</summary>
    /// <returns>The omitted-payments settlement assertion task.</returns>
    [Fact]
    public async Task InvoiceWithoutInlinePaymentsStillSettles()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var stack = await keycloak.StackAsync(cancellationToken).ConfigureAwait(true);
        var token = (await keycloak.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true)).AccessToken;
        using var customer = new CommerceHttp(stack.CustomerGatewayAddress);
        var checkout = await CommerceFlow.CreatePayableOrderAsync(
            stack,
            customer,
            token,
            CommerceTestConfiguration.SharedOfferId,
            [],
            cancellationToken).ConfigureAwait(true);
        var paidThrough = FuturePaidThrough();
        stack.Stripe.MarkPaid(checkout.OrderId, paidThrough);
        stack.Stripe.SetInlineInvoicePaymentsOmitted(checkout.OrderId);
        await SettleCheckoutAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);

        (await PaymentStatusAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true)).ShouldBe(2);
        (await PaidThroughAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true)).ShouldBe(paidThrough);
    }

    /// <summary>Every invoice payment page is consumed before funding is resolved.</summary>
    /// <returns>The paginated-payments settlement assertion task.</returns>
    [Fact]
    public async Task PaginatedInvoicePaymentsAreFullyConsumed()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var stack = await keycloak.StackAsync(cancellationToken).ConfigureAwait(true);
        var token = (await keycloak.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true)).AccessToken;
        using var customer = new CommerceHttp(stack.CustomerGatewayAddress);
        var checkout = await CommerceFlow.CreatePayableOrderAsync(
            stack,
            customer,
            token,
            CommerceTestConfiguration.SharedOfferId,
            [],
            cancellationToken).ConfigureAwait(true);
        var paidThrough = FuturePaidThrough();
        stack.Stripe.MarkPaid(checkout.OrderId, paidThrough);
        stack.Stripe.SetInvoicePaymentsSplitAcrossPages(checkout.OrderId);
        await SettleCheckoutAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);

        (await PaymentStatusAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true)).ShouldBe(2);
        (await PaidThroughAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true)).ShouldBe(paidThrough);
    }

    /// <summary>The recurring line-item period, not the invoice header, defines the paid window.</summary>
    /// <returns>The line-period authority assertion task.</returns>
    [Fact]
    public async Task RecurringLinePeriodDefinesPaidWindowWhenHeaderDiffers()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var stack = await keycloak.StackAsync(cancellationToken).ConfigureAwait(true);
        var token = (await keycloak.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true)).AccessToken;
        using var customer = new CommerceHttp(stack.CustomerGatewayAddress);
        var checkout = await CommerceFlow.CreatePayableOrderAsync(
            stack,
            customer,
            token,
            CommerceTestConfiguration.SharedOfferId,
            [],
            cancellationToken).ConfigureAwait(true);
        var lineStart = stack.Stripe.Now;
        var lineEnd = lineStart.AddMonths(1);
        var headerStart = stack.Stripe.Now.AddDays(1);
        var headerEnd = stack.Stripe.Now.AddDays(4);
        stack.Stripe.MarkPaid(checkout.OrderId, lineEnd);
        stack.Stripe.SetInvoicePeriods(checkout.OrderId, headerStart, headerEnd, lineStart, lineEnd);
        await SettleCheckoutAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);

        var paidThrough = await PaidThroughAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        paidThrough.ShouldBe(lineEnd);
        paidThrough.ShouldNotBe(headerEnd);
    }

    /// <summary>An open latest renewal invoice never extends the stored paid proof.</summary>
    /// <returns>The open-renewal assertion task.</returns>
    [Fact]
    public async Task OpenLatestRenewalDoesNotExtendPaidProof()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var stack = await keycloak.StackAsync(cancellationToken).ConfigureAwait(true);
        var token = (await keycloak.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true)).AccessToken;
        using var customer = new CommerceHttp(stack.CustomerGatewayAddress);
        var checkout = await CommerceFlow.CreatePayableOrderAsync(
            stack,
            customer,
            token,
            CommerceTestConfiguration.SharedOfferId,
            [],
            cancellationToken).ConfigureAwait(true);
        var firstPaidThrough = FuturePaidThrough();
        stack.Stripe.MarkPaid(checkout.OrderId, firstPaidThrough);
        await SettleCheckoutAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        var settled = await PaidThroughAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        settled.ShouldBe(firstPaidThrough);

        var renewalLineEnd = firstPaidThrough.AddMonths(1);
        stack.Stripe.OpenLatestRenewal(
            checkout.OrderId,
            headerStart: firstPaidThrough,
            headerEnd: firstPaidThrough.AddMonths(2),
            lineStart: firstPaidThrough,
            lineEnd: renewalLineEnd);
        var renewalEvent = "evt_conformance_renewal_" + checkout.OrderId.ToString("N");
        await CommerceFlow.WebhookAsync(stack, renewalEvent, "invoice.created", checkout.OrderId, "invoice", cancellationToken)
            .ConfigureAwait(true);
        await CommerceFlow.WaitReceiptCompletedAsync(stack, renewalEvent, cancellationToken).ConfigureAwait(true);

        var remaining = await PaidThroughAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        remaining.ShouldBe(firstPaidThrough);
        remaining.ShouldNotBe(renewalLineEnd);
        (await PaymentStatusAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true)).ShouldBe(2);
    }

    /// <summary>Refunding the stored funding invoice disables paid proof while a renewal is open.</summary>
    /// <returns>The open-renewal refund assertion task.</returns>
    [Fact]
    public async Task RefundOfStoredFundingInvoiceDisablesPaidProofWhileRenewalIsOpen()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var stack = await keycloak.StackAsync(cancellationToken).ConfigureAwait(true);
        var token = (await keycloak.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true)).AccessToken;
        using var customer = new CommerceHttp(stack.CustomerGatewayAddress);
        var checkout = await CommerceFlow.CreatePayableOrderAsync(
            stack,
            customer,
            token,
            CommerceTestConfiguration.SharedOfferId,
            [],
            cancellationToken).ConfigureAwait(true);
        var firstPaidThrough = FuturePaidThrough();
        stack.Stripe.MarkPaid(checkout.OrderId, firstPaidThrough);
        await SettleCheckoutAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        (await PaidThroughAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true)).ShouldBe(firstPaidThrough);

        stack.Stripe.OpenLatestRenewal(
            checkout.OrderId,
            headerStart: firstPaidThrough,
            headerEnd: firstPaidThrough.AddMonths(2),
            lineStart: firstPaidThrough,
            lineEnd: firstPaidThrough.AddMonths(1));
        var renewalEvent = "evt_conformance_renewal_refund_" + checkout.OrderId.ToString("N");
        await CommerceFlow.WebhookAsync(stack, renewalEvent, "invoice.created", checkout.OrderId, "invoice", cancellationToken)
            .ConfigureAwait(true);
        await CommerceFlow.WaitReceiptCompletedAsync(stack, renewalEvent, cancellationToken).ConfigureAwait(true);
        (await PaidThroughAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true)).ShouldBe(firstPaidThrough);

        stack.Stripe.SetRefunded(checkout.OrderId, refunded: true);
        var refundEvent = "evt_conformance_renewal_refund_charge_" + checkout.OrderId.ToString("N");
        await CommerceFlow.WebhookAsync(stack, refundEvent, "charge.refunded", checkout.OrderId, "charge", cancellationToken)
            .ConfigureAwait(true);
        await CommerceFlow.WaitReceiptCompletedAsync(stack, refundEvent, cancellationToken).ConfigureAwait(true);
        await WaitProofDisabledAsync(
            stack,
            checkout.OrderId,
            "The refunded stored funding invoice kept paid proof while the renewal was open.",
            cancellationToken).ConfigureAwait(true);

        (await PaidThroughAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true)).ShouldBeNull();
        (await Db.ScalarAsync(
            stack.Postgres.Orders.ConnectionString,
            """SELECT count(*) FROM orders."ReconciliationJobs" WHERE "OrderId" = $1 AND "Kind" = 3 AND "Status" = 1 AND "IsDeleted" = FALSE""",
            cancellationToken,
            checkout.OrderId).ConfigureAwait(true))
            .ShouldBeGreaterThanOrEqualTo(1, "The open renewal must remain actionable after the old proof is revoked.");
    }

    /// <summary>A refund on the PaymentIntent funding charge disables paid proof.</summary>
    /// <returns>The refund assertion task.</returns>
    [Fact]
    public async Task RefundOnPaymentIntentFundingChargeDisablesPaidProof()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var stack = await keycloak.StackAsync(cancellationToken).ConfigureAwait(true);
        var token = (await keycloak.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true)).AccessToken;
        using var customer = new CommerceHttp(stack.CustomerGatewayAddress);
        var checkout = await CreatePaidPaymentIntentCheckoutAsync(stack, customer, token, cancellationToken).ConfigureAwait(true);
        stack.Stripe.SetRefunded(checkout.OrderId, refunded: true);
        var refundEvent = "evt_conformance_refund_" + checkout.OrderId.ToString("N");
        await CommerceFlow.WebhookAsync(stack, refundEvent, "charge.refunded", checkout.OrderId, "charge", cancellationToken)
            .ConfigureAwait(true);
        await CommerceFlow.WaitReceiptCompletedAsync(stack, refundEvent, cancellationToken).ConfigureAwait(true);
        await WaitProofDisabledAsync(stack, checkout.OrderId, "The refunded PaymentIntent funding charge kept paid proof.", cancellationToken)
            .ConfigureAwait(true);

        (await PaidThroughAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true)).ShouldBeNull();
    }

    /// <summary>A dispute on the PaymentIntent funding charge disables paid proof.</summary>
    /// <returns>The dispute assertion task.</returns>
    [Fact]
    public async Task DisputeOnPaymentIntentFundingChargeDisablesPaidProof()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var stack = await keycloak.StackAsync(cancellationToken).ConfigureAwait(true);
        var token = (await keycloak.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true)).AccessToken;
        using var customer = new CommerceHttp(stack.CustomerGatewayAddress);
        var checkout = await CreatePaidPaymentIntentCheckoutAsync(stack, customer, token, cancellationToken).ConfigureAwait(true);
        stack.Stripe.SetDisputed(checkout.OrderId, disputed: true);
        var disputeEvent = "evt_conformance_dispute_" + checkout.OrderId.ToString("N");
        await CommerceFlow.WebhookAsync(stack, disputeEvent, "charge.dispute.created", checkout.OrderId, "dispute", cancellationToken)
            .ConfigureAwait(true);
        await CommerceFlow.WaitReceiptCompletedAsync(stack, disputeEvent, cancellationToken).ConfigureAwait(true);
        await WaitProofDisabledAsync(stack, checkout.OrderId, "The disputed PaymentIntent funding charge kept paid proof.", cancellationToken)
            .ConfigureAwait(true);

        (await PaidThroughAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true)).ShouldBeNull();
    }

    /// <summary>An expired unpaid checkout session settles verification instead of rescheduling it.</summary>
    /// <returns>The terminal-session assertion task.</returns>
    [Fact]
    public async Task ExpiredCheckoutSessionSettlesVerificationWithoutRescheduling()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var stack = await keycloak.StackAsync(cancellationToken).ConfigureAwait(true);
        var token = (await keycloak.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true)).AccessToken;
        using var customer = new CommerceHttp(stack.CustomerGatewayAddress);
        var checkout = await CommerceFlow.CreatePayableOrderAsync(
            stack,
            customer,
            token,
            CommerceTestConfiguration.SharedOfferId,
            [],
            cancellationToken).ConfigureAwait(true);
        var connectionString = stack.Postgres.Orders.ConnectionString;
        await BoundedWait.UntilAsync(
            async probe => await Db.ScalarAsync(
                connectionString,
                """SELECT count(*) FROM orders."ReconciliationJobs" WHERE "OrderId" = $1 AND "Kind" = 2 AND "Status" = 1 AND "IsDeleted" = FALSE""",
                probe,
                checkout.OrderId).ConfigureAwait(true) >= 1,
            TimeSpan.FromSeconds(30),
            "Binding the checkout did not start durable payment verification.",
            cancellationToken).ConfigureAwait(true);

        stack.Stripe.SetSessionExpired(checkout.OrderId);
        var expiredEvent = "evt_conformance_expired_" + checkout.OrderId.ToString("N");
        await CommerceFlow.WebhookAsync(stack, expiredEvent, "checkout.session.expired", checkout.OrderId, "checkout.session", cancellationToken)
            .ConfigureAwait(true);
        await CommerceFlow.WaitReceiptCompletedAsync(stack, expiredEvent, cancellationToken).ConfigureAwait(true);
        await BoundedWait.UntilAsync(
            async probe => await ReconciliationJobCountAsync(stack, checkout.OrderId, 2, probe).ConfigureAwait(true) >= 1,
            TimeSpan.FromSeconds(60),
            "The expired checkout session kept rescheduling verification.",
            cancellationToken).ConfigureAwait(true);

        (await PaymentStatusAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true)).ShouldBe(1);
        (await PaidThroughAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true)).ShouldBeNull();
        (await ReconciliationJobCountAsync(stack, checkout.OrderId, 1, cancellationToken).ConfigureAwait(true)).ShouldBe(0);
    }

    private static DateTimeOffset FuturePaidThrough()
    {
        var future = DateTimeOffset.UtcNow.AddMonths(1);
        return DateTimeOffset.FromUnixTimeSeconds(future.ToUnixTimeSeconds());
    }

    private static async Task AssertRejectedAsync(
        HttpClient client,
        string forbiddenField,
        string parameter,
        CancellationToken cancellationToken)
    {
        var orderId = Guid.NewGuid();
        var fields = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["mode"] = "subscription",
            ["client_reference_id"] = orderId.ToString("D"),
            [forbiddenField] = string.Equals(parameter, "invoice_creation", StringComparison.Ordinal)
                ? "true"
                : orderId.ToString("D"),
        };
        using var content = new FormUrlEncodedContent(fields);
        using var response = await client.PostAsync(
            new Uri(client.BaseAddress!, "/v1/checkout/sessions"),
            content,
            cancellationToken).ConfigureAwait(false);
        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        body.ShouldContain("invalid_request_error");
        body.ShouldContain(parameter);
    }

    private static async Task<Checkout> CreatePaidPaymentIntentCheckoutAsync(
        CommerceStack stack,
        CommerceHttp customer,
        string token,
        CancellationToken cancellationToken)
    {
        var checkout = await CommerceFlow.CreatePayableOrderAsync(
            stack,
            customer,
            token,
            CommerceTestConfiguration.SharedOfferId,
            [],
            cancellationToken).ConfigureAwait(true);
        stack.Stripe.UsePaymentIntentBackedPayment(checkout.OrderId);
        stack.Stripe.MarkPaid(checkout.OrderId, FuturePaidThrough());
        await SettleCheckoutAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        return checkout;
    }

    private static async Task SettleCheckoutAsync(
        CommerceStack stack,
        Guid orderId,
        CancellationToken cancellationToken)
    {
        var eventId = "evt_conformance_paid_" + orderId.ToString("N");
        await CommerceFlow.WebhookAsync(stack, eventId, "checkout.session.completed", orderId, "checkout.session", cancellationToken)
            .ConfigureAwait(true);
        await CommerceFlow.WaitReceiptCompletedAsync(stack, eventId, cancellationToken).ConfigureAwait(true);
        await CommerceFlow.WaitPaymentAsync(stack, orderId, cancellationToken).ConfigureAwait(true);
    }

    private static Task WaitProofDisabledAsync(
        CommerceStack stack,
        Guid orderId,
        string because,
        CancellationToken cancellationToken) =>
        BoundedWait.UntilAsync(
            async token => await PaymentStatusAsync(stack, orderId, token).ConfigureAwait(true) != 2,
            TimeSpan.FromSeconds(60),
            because,
            cancellationToken);

    private static Task<long> PaymentStatusAsync(CommerceStack stack, Guid orderId, CancellationToken cancellationToken) =>
        Db.ScalarAsync(
            stack.Postgres.Orders.ConnectionString,
            "SELECT \"PaymentStatus\" FROM orders.\"Orders\" WHERE \"Id\" = $1",
            cancellationToken,
            orderId);

    private static Task<long> ReconciliationJobCountAsync(
        CommerceStack stack,
        Guid orderId,
        int status,
        CancellationToken cancellationToken) =>
        Db.ScalarAsync(
            stack.Postgres.Orders.ConnectionString,
            """SELECT count(*) FROM orders."ReconciliationJobs" WHERE "OrderId" = $1 AND "Kind" = 2 AND "Status" = $2 AND "IsDeleted" = FALSE""",
            cancellationToken,
            orderId,
            status);

    private static Task<DateTimeOffset?> PaidThroughAsync(CommerceStack stack, Guid orderId, CancellationToken cancellationToken) =>
        Db.TimestampAsync(
            stack.Postgres.Orders.ConnectionString,
            "SELECT \"PaidThrough\" FROM orders.\"Orders\" WHERE \"Id\" = $1",
            cancellationToken,
            orderId);

    private static Task<string?> ProviderChargeIdAsync(
        CommerceStack stack,
        Guid orderId,
        CancellationToken cancellationToken) =>
        Db.TextAsync(
            stack.Postgres.Orders.ConnectionString,
            "SELECT \"ProviderChargeId\" FROM orders.\"Orders\" WHERE \"Id\" = $1",
            cancellationToken,
            orderId);

    private static Task<string?> ProviderPaymentIntentIdAsync(
        CommerceStack stack,
        Guid orderId,
        CancellationToken cancellationToken) =>
        Db.TextAsync(
            stack.Postgres.Orders.ConnectionString,
            "SELECT \"ProviderPaymentIntentId\" FROM orders.\"Orders\" WHERE \"Id\" = $1",
            cancellationToken,
            orderId);

#pragma warning disable MA0004 // NpgsqlDataSource is disposed deterministically by await using.
    private static async Task<BillingOrder> LoadBillingOrderAsync(
        CommerceStack stack,
        Guid tenantId,
        Guid orderId,
        CancellationToken cancellationToken)
    {
        await using var dataSource = NpgsqlDataSource.Create(stack.Postgres.Orders.ConnectionString);
        var facts = await new OrderWorkStore(dataSource)
            .LoadAsync(tenantId.ToString("D"), orderId, cancellationToken)
            .ConfigureAwait(true);
        _ = facts.ShouldNotBeNull();
        return new BillingOrder(
            Guid.Parse(facts.TenantId),
            facts.OrderId,
            facts.SubscriptionId,
            facts.OfferId,
            facts.Tier == (int)Teck.Cloud.Commerce.Orders.Domain.Common.Tier.Dedicated ? "dedicated" : "shared",
            PriceSnapshot.Decode(facts.VerifiedPriceSnapshot),
            facts.SessionId,
            facts.ProviderSubscriptionId,
            facts.CheckoutRequestedAt,
            facts.ProviderInvoiceId,
            facts.PaidThrough);
    }
#pragma warning restore MA0004

    private static ServiceProvider BuildBillingProvider(CommerceStack stack, TimeProvider clock)
    {
        // The host composition always uses TimeProvider.System; this provider
        // exercises the real registration with a controllable clock instead.
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["CommerceOrders:Stripe:ApiBaseUrl"] = stack.Stripe.BaseUrl.ToString(),
                ["CommerceOrders:Stripe:SecretKey"] = stack.Stripe.ApiKey,
                ["CommerceOrders:Stripe:AccountId"] = StripeProviderFixture.AccountId,
                ["CommerceOrders:Stripe:Mode"] = "test",
                ["CommerceOrders:Stripe:CheckoutOrigin"] = "https://checkout.stripe.test",
                ["CommerceOrders:Stripe:SuccessUrl"] = "https://storefront.test/orders/{orderId}?status=success",
                ["CommerceOrders:Stripe:CancelUrl"] = "https://storefront.test/orders/{orderId}?status=cancel",
                ["CommerceOrders:Stripe:PriceIds:" + CommerceTestConfiguration.SharedOfferId] = StripeProviderFixture.SharedPriceId,
                ["CommerceOrders:Stripe:PriceIds:" + CommerceTestConfiguration.DedicatedOfferId] = StripeProviderFixture.DedicatedPriceId,
                ["CommerceOrders:Stripe:PriceIds:" + CommerceTestConfiguration.ReplicaAddOnCode] = StripeProviderFixture.ReplicaPriceId,
            })
            .Build();
        var services = new ServiceCollection();
        _ = services.AddSingleton(clock);
        _ = services.AddCommerceStripe(configuration);
        return services.BuildServiceProvider();
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class CreateAttemptDeadlineClock(
        StripeProviderFixture provider,
        Guid orderId,
        DateTimeOffset beforeSend,
        DateTimeOffset afterSend) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow()
            => provider.SessionCreateAttemptCount(orderId) > 1 ? afterSend : beforeSend;
    }
}
