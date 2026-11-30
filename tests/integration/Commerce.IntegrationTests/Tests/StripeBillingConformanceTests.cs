using System.Net;
using Commerce.IntegrationTests.Infrastructure;
using Shouldly;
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
        var paidThrough = stack.Stripe.Now.AddMonths(1);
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
        var firstPaidThrough = stack.Stripe.Now.AddMonths(1);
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
        stack.Stripe.MarkPaid(checkout.OrderId, stack.Stripe.Now.AddMonths(1));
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
}
