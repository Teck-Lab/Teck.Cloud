using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Commerce.IntegrationTests.Infrastructure;
using Grpc.Core;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using SharedKernel.Core.Database;
using SharedKernel.Core.MultiTenancy;
using Shouldly;
using Teck.Cloud.Commerce.Orders.Application.Orders.Billing;
using Teck.Cloud.Commerce.Orders.Application.Orders.Features.ApplyPaymentSnapshot.V1;
using Teck.Cloud.Commerce.Orders.Application.Orders.Features.CheckoutWork.V1;
using Teck.Cloud.Commerce.Orders.Application.Orders.Responses;
using Teck.Cloud.Commerce.Orders.Domain.Aggregates.Orders;
using Teck.Cloud.Commerce.Orders.Domain.Common;
using Teck.Cloud.Commerce.Orders.Infrastructure.Work;
using Xunit;

namespace Commerce.IntegrationTests.Tests;

/// <summary>Durable checkout, replay, reordering and generation fences over real infrastructure.</summary>
/// <param name="keycloak">The shared disposable identity provider.</param>
[Collection(CommerceIntegrationSuite.Name)]
public sealed class DurableCheckoutTests(CommerceKeycloakFixture keycloak)
{
    /// <summary>Malformed Commerce mutations return the stable validation problem, not a dependency failure.</summary>
    /// <returns>The validation assertion task.</returns>
    [Fact]
    public async Task MalformedCommerceMutationsReturnInvalidRequest()
    {
        var ct = TestContext.Current.CancellationToken;
        var stack = await keycloak.StackAsync(ct).ConfigureAwait(true);
        var customerToken = (await keycloak.CustomerTokenAsync(keycloak.CustomerA, ct).ConfigureAwait(true)).AccessToken;
        var staffToken = await keycloak.StaffTokenAsync(keycloak.StaffFull, ct).ConfigureAwait(true);
        using var customer = new CommerceHttp(stack.CustomerGatewayAddress);
        using var staff = new CommerceHttp(stack.AdminGatewayAddress);
        var order = $"/v1/admin/commerce/tenants/{keycloak.CustomerA.TenantId:D}/orders/{Guid.NewGuid():D}";
        var basket = await customer.PutAsync(
            "/v1/commerce/basket",
            customerToken,
            new JsonObject { ["expectedRevision"] = "0", ["selection"] = null },
            ct).ConfigureAwait(true);
        AssertMutationProblem(basket, HttpStatusCode.BadRequest, "invalid_request");
        var wrongAddOns = await customer.PutAsync(
            "/v1/commerce/basket",
            customerToken,
            new JsonObject
            {
                ["expectedRevision"] = 0,
                ["selection"] = new JsonObject
                {
                    ["offerId"] = CommerceTestConfiguration.SharedOfferId,
                    ["addOnCodes"] = new JsonArray((JsonNode?)null),
                },
            },
            ct).ConfigureAwait(true);
        AssertMutationProblem(wrongAddOns, HttpStatusCode.BadRequest, "invalid_request");
        var checkout = await customer.PostRawAsync(
            "/v1/commerce/orders",
            "{",
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["Authorization"] = "Bearer " + customerToken,
                ["Idempotency-Key"] = Guid.NewGuid().ToString("D"),
            },
            ct).ConfigureAwait(true);
        AssertMutationProblem(checkout, HttpStatusCode.BadRequest, "invalid_request");
        var decision = await staff.PostAsync(
            order + "/decision",
            staffToken,
            new JsonObject { ["decision"] = new JsonArray(), ["reason"] = "review", ["expectedRevision"] = 2 },
            ct).ConfigureAwait(true);
        AssertMutationProblem(decision, HttpStatusCode.BadRequest, "invalid_request");
        var evidence = await staff.PostAsync(
            order + "/placement-evidence",
            staffToken,
            new JsonObject { ["placementId"] = true, ["evidenceReference"] = "verified", ["expectedRevision"] = 2 },
            ct).ConfigureAwait(true);
        AssertMutationProblem(evidence, HttpStatusCode.BadRequest, "invalid_request");
    }

    /// <summary>All mutation shapes reject undeclared or ambiguous request members.</summary>
    /// <param name="endpoint">The route receiving the invalid body.</param>
    /// <param name="body">A representative invalid JSON object.</param>
    /// <returns>The response contract assertion task.</returns>
    [Theory]
    [InlineData("basket", """{"expectedRevision":0,"expectedRevision":0,"selection":null}""")]
    [InlineData("basket", """{"expectedRevision":0,"selection":{"offerId":"offer","offerId":"offer","addOnCodes":[]}}""")]
    [InlineData("basket", """{"expectedRevision":0,"selection":{"offerId":"offer","addOnCodes":[],"price":1}}""")]
    [InlineData("basket", """{"expectedRevision":0,"selection":null,"Selection":null}""")]
    [InlineData("checkout", """{"basketRevision":1,"currency":"USD"}""")]
    [InlineData("decision", """{"decision":"approve","reason":"review","expectedRevision":1,"actorId":"other"}""")]
    [InlineData("placement-evidence", """{"placementId":"22222222-2222-4222-8222-222222222222","evidenceReference":"verified","expectedRevision":1,"extra":null}""")]
    public async Task UndeclaredOrDuplicateCommerceMutationMembersReturnInvalidRequest(string endpoint, string body)
    {
        var ct = TestContext.Current.CancellationToken;
        var stack = await keycloak.StackAsync(ct).ConfigureAwait(true);
        var staff = string.Equals(endpoint, "decision", StringComparison.Ordinal)
            || string.Equals(endpoint, "placement-evidence", StringComparison.Ordinal);
        var token = staff
            ? await keycloak.StaffTokenAsync(keycloak.StaffFull, ct).ConfigureAwait(true)
            : (await keycloak.CustomerTokenAsync(keycloak.CustomerA, ct).ConfigureAwait(true)).AccessToken;
        var path = endpoint switch
        {
            "basket" => "/v1/commerce/basket",
            "checkout" => "/v1/commerce/orders",
            _ => $"/v1/admin/commerce/tenants/{keycloak.CustomerA.TenantId:D}/orders/{Guid.NewGuid():D}/{endpoint}",
        };
        var method = string.Equals(endpoint, "basket", StringComparison.Ordinal) ? HttpMethod.Put : HttpMethod.Post;
        using var client = new CommerceHttp(staff ? stack.AdminGatewayAddress : stack.CustomerGatewayAddress);
        using var request = new HttpRequestMessage(method, path) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (string.Equals(endpoint, "checkout", StringComparison.Ordinal))
        {
            _ = request.Headers.TryAddWithoutValidation("Idempotency-Key", Guid.NewGuid().ToString("D"));
        }

        using var response = await client.Client.SendAsync(request, ct).ConfigureAwait(true);
        var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(true);
        AssertMutationProblem(new ApiResponse(response.StatusCode, text), HttpStatusCode.BadRequest, "invalid_request");
    }

    /// <summary>A stale clear and competing initial or subsequent writes never overwrite the winning basket.</summary>
    /// <returns>The basket conflict assertion task.</returns>
    [Fact]
    public async Task BasketConflictsPreserveTheWinningRevision()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var stack = await CommerceStack.StartAsync(keycloak, ct).ConfigureAwait(true);
        var token = (await keycloak.CustomerTokenAsync(keycloak.CustomerA, ct).ConfigureAwait(true)).AccessToken;
        using var customer = new CommerceHttp(stack.CustomerGatewayAddress);
        const string path = "/v1/commerce/basket";
        var staleClear = await customer.PutAsync(
            path,
            token,
            new JsonObject { ["expectedRevision"] = 1, ["selection"] = null },
            ct).ConfigureAwait(true);
        AssertMutationProblem(staleClear, HttpStatusCode.Conflict, "stale_revision");

        var connectionString = stack.Postgres.Orders.ConnectionString;
        var inserted = await AssertRaceAsync(0).ConfigureAwait(true);
        var updated = await AssertRaceAsync(1).ConfigureAwait(true);
        updated.ShouldBe(inserted);

        var stale = await customer.PutAsync(path, token, BasketWrite(1, CommerceTestConfiguration.SharedOfferId), ct).ConfigureAwait(true);
        AssertMutationProblem(stale, HttpStatusCode.Conflict, "stale_revision");

        async Task<Guid> AssertRaceAsync(uint revision)
        {
            Task<ApiResponse> WriteAsync(string offerId)
            {
                return customer.PutAsync(path, token, BasketWrite(revision, offerId), ct);
            }

            var results = await RaceBasketWritesAsync(connectionString, revision == 0, WriteAsync, ct).ConfigureAwait(true);
            var winner = AssertBasketWinner(results, revision + 1);
            var current = await customer.GetAsync(path, token, ct).ConfigureAwait(true);
            current.Status.ShouldBe(HttpStatusCode.OK, current.Body);
            JsonNode.DeepEquals(current.Json(), winner).ShouldBeTrue();
            return await AssertCommittedBasketAsync(connectionString, keycloak.CustomerA, winner, ct).ConfigureAwait(true);
        }
    }

    /// <summary>One intent survives concurrency, restart and basket replacement.</summary>
    /// <returns>The durability assertion task.</returns>
    [Fact]
    public async Task ConcurrentRestartAndBasketReplacementKeepOneIntent()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var stack = await keycloak.StackAsync(cancellationToken).ConfigureAwait(true);
        var token = (await keycloak.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true)).AccessToken;
        using var customer = new CommerceHttp(stack.CustomerGatewayAddress);
        var basket = await CommerceFlow.PutBasketAsync(
            customer,
            token,
            CommerceTestConfiguration.SharedOfferId,
            [],
            cancellationToken).ConfigureAwait(true);
        var body = new JsonObject { ["basketRevision"] = basket.Revision };
        var headers = new Dictionary<string, string>(StringComparer.Ordinal) { ["Idempotency-Key"] = Guid.NewGuid().ToString("D") };

        var orderId = await CreateConcurrentIntentAsync(customer, token, body, headers, cancellationToken).ConfigureAwait(true);
        await BoundedWait.UntilAsync(
            _ => Task.FromResult(stack.Stripe.CreateCount(orderId) == 1),
            TimeSpan.FromSeconds(20),
            "Concurrent identical intents created more than one provider session.",
            cancellationToken).ConfigureAwait(true);
        stack.Stripe.State(orderId).CreateCount.ShouldBe(1);
        (await Db.ScalarAsync(
            stack.Postgres.Orders.ConnectionString,
            "SELECT count(*) FROM orders.\"IdempotencyReceipts\" WHERE \"OrderId\" = $1",
            cancellationToken,
            orderId).ConfigureAwait(true)).ShouldBe(1);

        await stack.RestartOrdersAsync(cancellationToken).ConfigureAwait(true);
        var replay = await customer.PostAsync("/v1/commerce/orders", token, body, cancellationToken, headers).ConfigureAwait(true);
        replay.Status.ShouldBe(HttpStatusCode.Created, replay.Body);
        Guid.Parse(replay.Json()["order"]!["orderId"]!.GetValue<string>()).ShouldBe(orderId);
        stack.Stripe.State(orderId).CreateCount.ShouldBe(1);

        await AssertIdempotencyConflictsAsync(customer, token, body, headers, basket.Revision + 1, cancellationToken).ConfigureAwait(true);
        await AssertEmptyBasketRejectsOrderAsync(customer, token, cancellationToken).ConfigureAwait(true);
    }

    /// <summary>Reordered and duplicated provider notifications cannot regress a paid period.</summary>
    /// <returns>The reordering assertion task.</returns>
    [Fact]
    public async Task PaidAndUnpaidNotificationsNeverRegressCurrentState()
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
        stack.Stripe.MarkPaid(checkout.OrderId, stack.Stripe.Now.AddMonths(1));
        var paidEvent = "evt_reorder_paid_" + checkout.OrderId.ToString("N");
        await CommerceFlow.WebhookAsync(stack, paidEvent, "checkout.session.completed", checkout.OrderId, "checkout.session", cancellationToken).ConfigureAwait(true);
        await CommerceFlow.WaitReceiptCompletedAsync(stack, paidEvent, cancellationToken).ConfigureAwait(true);
        await CommerceFlow.WaitPaymentAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        var paidThrough = await Db.TimestampAsync(
            stack.Postgres.Orders.ConnectionString,
            "SELECT \"PaidThrough\" FROM orders.\"Orders\" WHERE \"Id\" = $1",
            cancellationToken,
            checkout.OrderId).ConfigureAwait(true);

        stack.Stripe.MarkUnpaid(checkout.OrderId);
        var unpaidEvent = "evt_reorder_unpaid_" + checkout.OrderId.ToString("N");
        await CommerceFlow.WebhookAsync(stack, unpaidEvent, "checkout.session.completed", checkout.OrderId, "checkout.session", cancellationToken).ConfigureAwait(true);
        await CommerceFlow.WaitReceiptCompletedAsync(stack, unpaidEvent, cancellationToken).ConfigureAwait(true);
        (await Db.ScalarAsync(
            stack.Postgres.Orders.ConnectionString,
            "SELECT \"PaymentStatus\" FROM orders.\"Orders\" WHERE \"Id\" = $1",
            cancellationToken,
            checkout.OrderId).ConfigureAwait(true)).ShouldBe(2);
        (await Db.TimestampAsync(
            stack.Postgres.Orders.ConnectionString,
            "SELECT \"PaidThrough\" FROM orders.\"Orders\" WHERE \"Id\" = $1",
            cancellationToken,
            checkout.OrderId).ConfigureAwait(true)).ShouldBe(paidThrough);

        using var webhook = new CommerceHttp(stack.OrdersHttpAddress);
        var replay = await webhook.PostRawAsync(
            CommerceFlow.WebhookPath,
            stack.Stripe.WebhookPayload(paidEvent, "checkout.session.completed", checkout.OrderId, "checkout.session"),
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["Stripe-Signature"] = stack.Stripe.SignatureHeader(
                    stack.Stripe.WebhookPayload(paidEvent, "checkout.session.completed", checkout.OrderId, "checkout.session"),
                    DateTimeOffset.UtcNow),
            },
            cancellationToken).ConfigureAwait(true);
        replay.Status.ShouldBeOneOf(HttpStatusCode.OK, HttpStatusCode.Accepted, HttpStatusCode.NoContent);
        (await Db.ScalarAsync(
            stack.Postgres.Orders.ConnectionString,
            "SELECT count(*) FROM orders.\"ProviderEventReceipts\" WHERE \"EventId\" = $1",
            cancellationToken,
            paidEvent).ConfigureAwait(true)).ShouldBe(1);
    }

#pragma warning disable MA0051 // Paid-proof scenarios read as one ordered provider sequence.
    /// <summary>A settled invoice whose paid period starts in the future never funds the current decision.</summary>
    /// <returns>The future-period assertion task.</returns>
    [Fact]
    public async Task FuturePeriodPaidInvoiceDoesNotFundCurrentDecisionOrLicensing()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var stack = await keycloak.StackAsync(cancellationToken).ConfigureAwait(true);
        var customerToken = (await keycloak.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true)).AccessToken;
        var staffToken = await keycloak.StaffTokenAsync(keycloak.StaffFull, cancellationToken).ConfigureAwait(true);
        using var customer = new CommerceHttp(stack.CustomerGatewayAddress);
        using var admin = new CommerceHttp(stack.AdminGatewayAddress);
        var checkout = await CommerceFlow.ActivateAsync(
            stack,
            customer,
            admin,
            keycloak.CustomerA,
            customerToken,
            staffToken,
            "shared",
            [],
            cancellationToken).ConfigureAwait(true);
        var generation = await CommerceFlow.DesiredRevisionAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        generation.ShouldBeGreaterThan(0u);
        var active = await CommerceFlow.CustomerOrderAsync(customer, customerToken, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        var document = active["license"]!["document"]!.GetValue<string>();
        var eligible = await CommerceFlow.GetCurrentLicenseAsync(
            stack,
            keycloak.CustomerA.TenantId,
            checkout.OrderId,
            checkout.SubscriptionId,
            generation,
            cancellationToken).ConfigureAwait(true);
        eligible.License.Document.ShouldBe(document);

        var futureStart = DateTimeOffset.UtcNow.AddDays(2);
        var futureEnd = DateTimeOffset.UtcNow.AddMonths(1);
        stack.Stripe.SetInvoicePeriods(checkout.OrderId, futureStart, futureEnd, futureStart, futureEnd);
        stack.Stripe.MarkPaid(checkout.OrderId, futureEnd);

        // Model the previous paid period ending while the provider has already
        // settled a future-starting invoice. The adapter must not extend proof.
        (await ExecuteAsync(
            stack,
            """WITH expired AS (UPDATE orders."Orders" SET "PaidThrough" = now() - interval '1 minute' WHERE "Id" = $1 RETURNING 1) SELECT count(*) FROM expired""",
            cancellationToken,
            checkout.OrderId).ConfigureAwait(true)).ShouldBe(1);
        var futureEvent = "evt_future_period_" + checkout.OrderId.ToString("N");
        await CommerceFlow.WebhookAsync(
            stack,
            futureEvent,
            "checkout.session.completed",
            checkout.OrderId,
            "checkout.session",
            cancellationToken).ConfigureAwait(true);
        await CommerceFlow.WaitReceiptCompletedAsync(stack, futureEvent, cancellationToken).ConfigureAwait(true);

        var connectionString = stack.Postgres.Orders.ConnectionString;
        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        var scope = stack.Orders.Application.Services.CreateAsyncScope();
        await using var scopeLifetime = scope.ConfigureAwait(true);
        var billing = scope.ServiceProvider.GetRequiredService<ICommerceBilling>();
        var facts = await new OrderWorkStore(dataSource).LoadAsync(keycloak.CustomerA.TenantId.ToString("D"), checkout.OrderId, cancellationToken).ConfigureAwait(true);
        _ = facts.ShouldNotBeNull();
        var snapshot = await billing.ReconcileAsync(ToBillingOrder(facts), cancellationToken).ConfigureAwait(true);
        snapshot.Status.ShouldBe(BillingEvidenceStatus.Pending);
        Math.Abs((snapshot.PaidPeriodStart!.Value - futureStart).TotalSeconds).ShouldBeLessThan(2);
        Math.Abs((snapshot.PaidPeriodEnd!.Value - futureEnd).TotalSeconds).ShouldBeLessThan(2);

        var committedPaidThrough = await Db.TimestampAsync(
            connectionString,
            """SELECT "PaidThrough" FROM orders."Orders" WHERE "Id" = $1""",
            cancellationToken,
            checkout.OrderId).ConfigureAwait(true);
        _ = committedPaidThrough.ShouldNotBeNull();
        committedPaidThrough.Value.ShouldBeLessThan(DateTimeOffset.UtcNow);

        var miss = await CommerceFlow.GetCurrentLicenseMissAsync(
            stack,
            keycloak.CustomerA.TenantId,
            checkout.OrderId,
            checkout.SubscriptionId,
            generation,
            cancellationToken).ConfigureAwait(true);
        miss.StatusCode.ShouldBe(StatusCode.NotFound);
        var verified = await CommerceFlow.VerifyAsync(
            stack,
            document,
            keycloak.CustomerA.TenantId,
            checkout.SubscriptionId,
            cancellationToken).ConfigureAwait(true);
        verified.Valid.ShouldBeFalse();
        verified.Rejection.ShouldBe(Teck.Cloud.Commerce.Licensing.V2.RejectionCode.Revoked);
    }

    /// <summary>A lost dispute reverses funding while a won dispute keeps the current paid period.</summary>
    /// <returns>The dispute reversal assertion task.</returns>
    [Fact]
    public async Task LostDisputeReversalWithdrawsPaidProofAndBothLicensingRpcs()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var stack = await keycloak.StackAsync(cancellationToken).ConfigureAwait(true);
        var customerToken = (await keycloak.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true)).AccessToken;
        var staffToken = await keycloak.StaffTokenAsync(keycloak.StaffFull, cancellationToken).ConfigureAwait(true);
        using var customer = new CommerceHttp(stack.CustomerGatewayAddress);
        using var admin = new CommerceHttp(stack.AdminGatewayAddress);
        var checkout = await CommerceFlow.ActivateAsync(
            stack,
            customer,
            admin,
            keycloak.CustomerA,
            customerToken,
            staffToken,
            "shared",
            [],
            cancellationToken).ConfigureAwait(true);
        var generation = await CommerceFlow.DesiredRevisionAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        generation.ShouldBeGreaterThan(0u);
        var active = await CommerceFlow.CustomerOrderAsync(customer, customerToken, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        var document = active["license"]!["document"]!.GetValue<string>();
        _ = await CommerceFlow.GetCurrentLicenseAsync(
            stack,
            keycloak.CustomerA.TenantId,
            checkout.OrderId,
            checkout.SubscriptionId,
            generation,
            cancellationToken).ConfigureAwait(true);

        stack.Stripe.SetDisputeStatus(checkout.OrderId, "won");
        var wonEvent = "evt_dispute_won_" + checkout.OrderId.ToString("N");
        await CommerceFlow.WebhookAsync(stack, wonEvent, "charge.dispute.closed", checkout.OrderId, "dispute", cancellationToken).ConfigureAwait(true);
        await CommerceFlow.WaitReceiptCompletedAsync(stack, wonEvent, cancellationToken).ConfigureAwait(true);
        var won = await CommerceFlow.CustomerOrderAsync(customer, customerToken, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        string.Equals((string?)won["status"], "active", StringComparison.Ordinal).ShouldBeTrue(won.ToJsonString());
        var stillEligible = await CommerceFlow.GetCurrentLicenseAsync(
            stack,
            keycloak.CustomerA.TenantId,
            checkout.OrderId,
            checkout.SubscriptionId,
            generation,
            cancellationToken).ConfigureAwait(true);
        stillEligible.License.Document.ShouldBe(document);

        stack.Stripe.SetDisputeStatus(checkout.OrderId, "lost");
        var lostEvent = "evt_dispute_lost_" + checkout.OrderId.ToString("N");
        await CommerceFlow.WebhookAsync(stack, lostEvent, "charge.dispute.closed", checkout.OrderId, "dispute", cancellationToken).ConfigureAwait(true);
        await CommerceFlow.WaitReceiptCompletedAsync(stack, lostEvent, cancellationToken).ConfigureAwait(true);
        var connectionString = stack.Postgres.Orders.ConnectionString;
        await BoundedWait.UntilAsync(
            async probe => await Db.ScalarAsync(
                connectionString,
                """SELECT "PaymentStatus" FROM orders."Orders" WHERE "Id" = $1""",
                probe,
                checkout.OrderId).ConfigureAwait(true) == 1
                && await Db.TimestampAsync(
                    connectionString,
                    """SELECT "PaidThrough" FROM orders."Orders" WHERE "Id" = $1""",
                    probe,
                    checkout.OrderId).ConfigureAwait(true) is null,
            TimeSpan.FromSeconds(90),
            "A lost dispute did not withdraw the paid proof.",
            cancellationToken).ConfigureAwait(true);

        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        var scope = stack.Orders.Application.Services.CreateAsyncScope();
        await using var scopeLifetime = scope.ConfigureAwait(true);
        var billing = scope.ServiceProvider.GetRequiredService<ICommerceBilling>();
        var facts = await new OrderWorkStore(dataSource).LoadAsync(keycloak.CustomerA.TenantId.ToString("D"), checkout.OrderId, cancellationToken).ConfigureAwait(true);
        _ = facts.ShouldNotBeNull();
        var snapshot = await billing.ReconcileAsync(ToBillingOrder(facts), cancellationToken).ConfigureAwait(true);
        snapshot.Status.ShouldBe(BillingEvidenceStatus.Refunded);

        var miss = await CommerceFlow.GetCurrentLicenseMissAsync(
            stack,
            keycloak.CustomerA.TenantId,
            checkout.OrderId,
            checkout.SubscriptionId,
            generation,
            cancellationToken).ConfigureAwait(true);
        miss.StatusCode.ShouldBe(StatusCode.NotFound);
        var verified = await CommerceFlow.VerifyAsync(
            stack,
            document,
            keycloak.CustomerA.TenantId,
            checkout.SubscriptionId,
            cancellationToken).ConfigureAwait(true);
        verified.Valid.ShouldBeFalse();
        verified.Rejection.ShouldBe(Teck.Cloud.Commerce.Licensing.V2.RejectionCode.Revoked);
    }

    /// <summary>A settled future renewal cannot mask loss of the invoice that funds today.</summary>
    /// <returns>The combined reversal assertion task.</returns>
    [Fact]
    public async Task SettledFutureRenewalCannotMaskLostFundingReversal()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var stack = await keycloak.StackAsync(cancellationToken).ConfigureAwait(true);
        var customerToken = (await keycloak.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true)).AccessToken;
        var staffToken = await keycloak.StaffTokenAsync(keycloak.StaffFull, cancellationToken).ConfigureAwait(true);
        using var customer = new CommerceHttp(stack.CustomerGatewayAddress);
        using var admin = new CommerceHttp(stack.AdminGatewayAddress);
        var checkout = await CommerceFlow.ActivateAsync(
            stack,
            customer,
            admin,
            keycloak.CustomerA,
            customerToken,
            staffToken,
            "shared",
            [],
            cancellationToken).ConfigureAwait(true);
        var generation = await CommerceFlow.DesiredRevisionAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        generation.ShouldBeGreaterThan(0u);
        var active = await CommerceFlow.CustomerOrderAsync(customer, customerToken, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        var document = active["license"]!["document"]!.GetValue<string>();

        var futureStart = DateTimeOffset.UtcNow.AddDays(2);
        var futureEnd = DateTimeOffset.UtcNow.AddMonths(1);
        stack.Stripe.OpenLatestRenewal(checkout.OrderId, futureStart, futureEnd, futureStart, futureEnd);
        stack.Stripe.MarkLatestRenewalPaid(checkout.OrderId);
        stack.Stripe.SetDisputeStatus(checkout.OrderId, "lost");
        var lostEvent = "evt_future_renewal_lost_" + checkout.OrderId.ToString("N");
        await CommerceFlow.WebhookAsync(
            stack,
            lostEvent,
            "charge.dispute.closed",
            checkout.OrderId,
            "dispute",
            cancellationToken).ConfigureAwait(true);
        await CommerceFlow.WaitReceiptCompletedAsync(stack, lostEvent, cancellationToken).ConfigureAwait(true);

        var connectionString = stack.Postgres.Orders.ConnectionString;
        await BoundedWait.UntilAsync(
            async probe => await Db.ScalarAsync(
                connectionString,
                """SELECT "PaymentStatus" FROM orders."Orders" WHERE "Id" = $1""",
                probe,
                checkout.OrderId).ConfigureAwait(true) == 1
                && await Db.TimestampAsync(
                    connectionString,
                    """SELECT "PaidThrough" FROM orders."Orders" WHERE "Id" = $1""",
                    probe,
                    checkout.OrderId).ConfigureAwait(true) is null,
            TimeSpan.FromSeconds(90),
            "The future renewal masked the stored funding reversal.",
            cancellationToken).ConfigureAwait(true);

        var miss = await CommerceFlow.GetCurrentLicenseMissAsync(
            stack,
            keycloak.CustomerA.TenantId,
            checkout.OrderId,
            checkout.SubscriptionId,
            generation,
            cancellationToken).ConfigureAwait(true);
        miss.StatusCode.ShouldBe(StatusCode.NotFound);
        var verified = await CommerceFlow.VerifyAsync(
            stack,
            document,
            keycloak.CustomerA.TenantId,
            checkout.SubscriptionId,
            cancellationToken).ConfigureAwait(true);
        verified.Valid.ShouldBeFalse();
        verified.Rejection.ShouldBe(Teck.Cloud.Commerce.Licensing.V2.RejectionCode.Revoked);
    }

#pragma warning restore MA0051

    /// <summary>Replacing ready evidence immediately invalidates the previous online license.</summary>
    /// <returns>The fenced-evidence assertion task.</returns>
    [Fact]
    public async Task EvidenceReplacementImmediatelyFailsOnlineLicenseVerification()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var stack = await keycloak.StackAsync(cancellationToken).ConfigureAwait(true);
        var customerToken = (await keycloak.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true)).AccessToken;
        var staffToken = await keycloak.StaffTokenAsync(keycloak.StaffFull, cancellationToken).ConfigureAwait(true);
        using var customer = new CommerceHttp(stack.CustomerGatewayAddress);
        using var admin = new CommerceHttp(stack.AdminGatewayAddress);
        var checkout = await CommerceFlow.ActivateAsync(
            stack,
            customer,
            admin,
            keycloak.CustomerA,
            customerToken,
            staffToken,
            "shared",
            [],
            cancellationToken).ConfigureAwait(true);
        var active = await CommerceFlow.CustomerOrderAsync(customer, customerToken, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        var document = active["license"]!["document"]!.GetValue<string>();
        var valid = await CommerceFlow.VerifyAsync(stack, document, keycloak.CustomerA.TenantId, checkout.SubscriptionId, cancellationToken).ConfigureAwait(true);
        valid.Valid.ShouldBeTrue();

        _ = await CommerceFlow.RecordEvidenceAsync(
            stack,
            admin,
            staffToken,
            keycloak.CustomerA.TenantId,
            checkout.OrderId,
            checkout.SubscriptionId,
            "shared",
            "replacement-evidence-" + Guid.NewGuid().ToString("N"),
            cancellationToken).ConfigureAwait(true);
        var revoked = await CommerceFlow.VerifyAsync(stack, document, keycloak.CustomerA.TenantId, checkout.SubscriptionId, cancellationToken).ConfigureAwait(true);
        revoked.Valid.ShouldBeFalse();
        revoked.Rejection.ShouldBe(Teck.Cloud.Commerce.Licensing.V2.RejectionCode.Revoked);
        var current = await CommerceFlow.CustomerOrderAsync(customer, customerToken, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        if (string.Equals((string?)current["status"], "active", StringComparison.Ordinal))
        {
            current["license"]!["document"]!.GetValue<string>().ShouldNotBe(document, StringComparer.Ordinal);
        }
        else
        {
            current["license"].ShouldBeNull();
        }
    }

    /// <summary>Unpaid, rejected and unready orders never receive a license.</summary>
    /// <returns>The negative-gate assertion task.</returns>
    [Fact]
    public async Task UnpaidRejectedAndUnreadyOrdersNeverActivate()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var stack = await keycloak.StackAsync(cancellationToken).ConfigureAwait(true);
        var staffToken = await keycloak.StaffTokenAsync(keycloak.StaffFull, cancellationToken).ConfigureAwait(true);
        using var customer = new CommerceHttp(stack.CustomerGatewayAddress);
        using var admin = new CommerceHttp(stack.AdminGatewayAddress);

        var unpaidToken = (await keycloak.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true)).AccessToken;
        var unpaid = await CommerceFlow.CreatePayableOrderAsync(stack, customer, unpaidToken, CommerceTestConfiguration.SharedOfferId, [], cancellationToken).ConfigureAwait(true);
        var unpaidEvent = "evt_unpaid_negative_" + unpaid.OrderId.ToString("N");
        await CommerceFlow.WebhookAsync(stack, unpaidEvent, "checkout.session.completed", unpaid.OrderId, "checkout.session", cancellationToken).ConfigureAwait(true);
        await CommerceFlow.WaitReceiptCompletedAsync(stack, unpaidEvent, cancellationToken).ConfigureAwait(true);
        await AssertNoLicenseAsync(stack, customer, admin, keycloak.StaffFull, unpaidToken, staffToken, keycloak.CustomerA.TenantId, unpaid.OrderId, "pendingPayment", cancellationToken).ConfigureAwait(true);

        var rejectedToken = (await keycloak.CustomerTokenAsync(keycloak.CustomerB, cancellationToken).ConfigureAwait(true)).AccessToken;
        var rejected = await CommerceFlow.CreatePayableOrderAsync(stack, customer, rejectedToken, CommerceTestConfiguration.SharedOfferId, [], cancellationToken).ConfigureAwait(true);
        stack.Stripe.MarkPaid(rejected.OrderId, stack.Stripe.Now.AddMonths(1));
        var rejectedEvent = "evt_rejected_" + rejected.OrderId.ToString("N");
        await CommerceFlow.WebhookAsync(stack, rejectedEvent, "checkout.session.completed", rejected.OrderId, "checkout.session", cancellationToken).ConfigureAwait(true);
        await CommerceFlow.WaitReceiptCompletedAsync(stack, rejectedEvent, cancellationToken).ConfigureAwait(true);
        await CommerceFlow.WaitPaymentAsync(stack, rejected.OrderId, cancellationToken).ConfigureAwait(true);
        var adminOrder = await CommerceFlow.AdminOrderAsync(admin, staffToken, keycloak.CustomerB.TenantId, rejected.OrderId, cancellationToken).ConfigureAwait(true);
        var decision = await CommerceFlow.AdminDecisionAsync(
            admin,
            staffToken,
            keycloak.CustomerB.TenantId,
            rejected.OrderId,
            "reject",
            "fixture-rejected",
            adminOrder["revision"]!.GetValue<uint>(),
            cancellationToken).ConfigureAwait(true);
        decision.Status.ShouldBe(HttpStatusCode.OK, decision.Body);
        await AssertNoLicenseAsync(stack, customer, admin, keycloak.StaffFull, rejectedToken, staffToken, keycloak.CustomerB.TenantId, rejected.OrderId, "rejected", cancellationToken).ConfigureAwait(true);

        var unreadyToken = (await keycloak.CustomerTokenAsync(keycloak.CustomerC, cancellationToken).ConfigureAwait(true)).AccessToken;
        var unready = await CommerceFlow.CreatePayableOrderAsync(stack, customer, unreadyToken, CommerceTestConfiguration.SharedOfferId, [], cancellationToken).ConfigureAwait(true);
        stack.Stripe.MarkPaid(unready.OrderId, stack.Stripe.Now.AddMonths(1));
        var unreadyEvent = "evt_unready_" + unready.OrderId.ToString("N");
        await CommerceFlow.WebhookAsync(stack, unreadyEvent, "checkout.session.completed", unready.OrderId, "checkout.session", cancellationToken).ConfigureAwait(true);
        await CommerceFlow.WaitReceiptCompletedAsync(stack, unreadyEvent, cancellationToken).ConfigureAwait(true);
        await CommerceFlow.WaitPaymentAsync(stack, unready.OrderId, cancellationToken).ConfigureAwait(true);
        _ = await CommerceFlow.ApproveAsync(stack, admin, staffToken, keycloak.CustomerC.TenantId, unready.OrderId, "fixture-unready", cancellationToken).ConfigureAwait(true);
        await AssertNoLicenseAsync(stack, customer, admin, keycloak.StaffFull, unreadyToken, staffToken, keycloak.CustomerC.TenantId, unready.OrderId, "pendingReadiness", cancellationToken).ConfigureAwait(true);
    }

    /// <summary>A bound checkout verifies a paid provider session without any webhook delivery.</summary>
    /// <returns>The lost-delivery assertion task.</returns>
    [Fact]
    public async Task BoundCheckoutVerifiesPaidSessionWithoutWebhook()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var stack = await keycloak.StackAsync(cancellationToken).ConfigureAwait(true);
        var token = (await keycloak.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true)).AccessToken;
        using var customer = new CommerceHttp(stack.CustomerGatewayAddress);
        var checkout = await CreateOrderAsync(customer, token, cancellationToken).ConfigureAwait(true);
        var connectionString = stack.Postgres.Orders.ConnectionString;

        await BoundedWait.UntilAsync(
            _ => Task.FromResult(stack.Stripe.CreateCount(checkout.OrderId) == 1),
            TimeSpan.FromSeconds(30),
            "The provider checkout was not created.",
            cancellationToken).ConfigureAwait(true);
        await BoundedWait.UntilAsync(
            async probe => await Db.ScalarAsync(
                connectionString,
                """SELECT count(*) FROM orders."ReconciliationJobs" WHERE "OrderId" = $1 AND "Kind" = 2 AND "ProviderEventReceiptId" IS NULL AND "IsDeleted" = FALSE""",
                probe,
                checkout.OrderId).ConfigureAwait(true) == 1,
            TimeSpan.FromSeconds(30),
            "Binding the checkout did not start durable payment verification.",
            cancellationToken).ConfigureAwait(true);
        (await Db.ScalarAsync(
            connectionString,
            """SELECT count(*) FROM orders."ProviderEventReceipts" WHERE "OrderId" = $1""",
            cancellationToken,
            checkout.OrderId).ConfigureAwait(true)).ShouldBe(0);

        stack.Stripe.MarkPaid(checkout.OrderId, DateTimeOffset.UtcNow.AddMonths(1));
        await WaitPaidAfterVerificationNudgeAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);

        (await Db.ScalarAsync(
            connectionString,
            """SELECT count(*) FROM orders."ReconciliationJobs" WHERE "OrderId" = $1 AND "Kind" = 2 AND "IsDeleted" = FALSE""",
            cancellationToken,
            checkout.OrderId).ConfigureAwait(true)).ShouldBe(1);
        await BoundedWait.UntilAsync(
            async probe => await Db.ScalarAsync(
                connectionString,
                """SELECT count(*) FROM orders."ReconciliationJobs" WHERE "OrderId" = $1 AND "Kind" = 2 AND "Status" = 2""",
                probe,
                checkout.OrderId).ConfigureAwait(true) == 1,
            TimeSpan.FromSeconds(30),
            "The durable verification job did not settle and complete.",
            cancellationToken).ConfigureAwait(true);
        (await Db.ScalarAsync(
            connectionString,
            """SELECT count(*) FROM orders."ProviderEventReceipts" WHERE "OrderId" = $1""",
            cancellationToken,
            checkout.OrderId).ConfigureAwait(true)).ShouldBe(0);
    }

    /// <summary>An older observation committed after a newer one cannot regress payment state.</summary>
    /// <returns>The overlapping-observation assertion task.</returns>
    [Fact]
    public async Task OverlappingPaymentObservationsNeverRegressCommittedState()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var stack = await keycloak.StackAsync(cancellationToken).ConfigureAwait(true);
        await using var dataSource = NpgsqlDataSource.Create(stack.Postgres.Orders.ConnectionString);
        var order = await ProviderReconciliationLeaseTestHelpers.SettleOrderAsync(keycloak, stack, cancellationToken).ConfigureAwait(true);
        await BoundedWait.UntilAsync(
            probe => ProviderReconciliationLeaseTestHelpers.HasPendingRenewalAsync(dataSource, order.OrderId, probe),
            TimeSpan.FromSeconds(30),
            "The paid order did not persist its renewal job.",
            cancellationToken).ConfigureAwait(true);
        await BoundedWait.UntilAsync(
            async probe => await Db.ScalarAsync(
                stack.Postgres.Orders.ConnectionString,
                """SELECT count(*) FROM orders."ReconciliationJobs" WHERE "OrderId" = $1 AND "Kind" = 2 AND "Status" = 1""",
                probe,
                order.OrderId).ConfigureAwait(true) == 0,
            TimeSpan.FromSeconds(30),
            "The paid order still had an in-flight verification job.",
            cancellationToken).ConfigureAwait(true);
        var renewal = await ProviderReconciliationLeaseTestHelpers.ReadRenewalAsync(dataSource, order.OrderId, cancellationToken).ConfigureAwait(true);
        var provider = stack.Stripe.State(order.OrderId);
        await AssertNewerObservationWinsAsync(
            stack,
            dataSource,
            order.TenantId,
            order.OrderId,
            renewal.JobId,
            provider.SessionId,
            provider.SubscriptionId,
            DateTimeOffset.UtcNow,
            cancellationToken).ConfigureAwait(true);
    }

#pragma warning disable MA0051 // End-to-end provider scenarios read better as one ordered sequence.
    /// <summary>Independent payment jobs share one order fence across the provider read and commit.</summary>
    /// <returns>The fence, reversal and stale-observation assertion task.</returns>
    [Fact]
    public async Task PaymentFenceSerializesOverlappingJobsAndReversalRevokesEligibility()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var stack = await keycloak.StackAsync(cancellationToken).ConfigureAwait(true);
        var customerToken = (await keycloak.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true)).AccessToken;
        var staffToken = await keycloak.StaffTokenAsync(keycloak.StaffFull, cancellationToken).ConfigureAwait(true);
        using var customer = new CommerceHttp(stack.CustomerGatewayAddress);
        using var admin = new CommerceHttp(stack.AdminGatewayAddress);
        var checkout = await CommerceFlow.ActivateAsync(
            stack,
            customer,
            admin,
            keycloak.CustomerA,
            customerToken,
            staffToken,
            "shared",
            [],
            cancellationToken).ConfigureAwait(true);
        var tenantId = keycloak.CustomerA.TenantId.ToString("D");
        var connectionString = stack.Postgres.Orders.ConnectionString;
        var active = await CommerceFlow.CustomerOrderAsync(customer, customerToken, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        var document = active["license"]!["document"]!.GetValue<string>();
        var desired = await CommerceFlow.DesiredRevisionAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        var eligible = await CommerceFlow.GetCurrentLicenseAsync(
            stack,
            keycloak.CustomerA.TenantId,
            checkout.OrderId,
            checkout.SubscriptionId,
            desired,
            cancellationToken).ConfigureAwait(true);
        eligible.License.Document.ShouldBe(document);

        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        var scope = stack.Orders.Application.Services.CreateAsyncScope();
        await using var scopeLifetime = scope.ConfigureAwait(true);
        var billing = scope.ServiceProvider.GetRequiredService<ICommerceBilling>();
        var facts = await new OrderWorkStore(dataSource).LoadAsync(tenantId, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        _ = facts.ShouldNotBeNull();
        var billingOrder = ToBillingOrder(facts);
        var paidSnapshot = await billing.ReconcileAsync(billingOrder, cancellationToken).ConfigureAwait(true);
        paidSnapshot.Status.ShouldBe(BillingEvidenceStatus.Paid);
        await AwaitNoPendingVerificationAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        var renewal = await ProviderReconciliationLeaseTestHelpers.ReadRenewalAsync(dataSource, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        stack.Stripe.SetRefunded(checkout.OrderId, refunded: true);
        var verificationJobId = await EnsurePendingVerificationJobAsync(stack, tenantId, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        var renewalToken = Guid.NewGuid();
        (await ForgeJobLeaseAsync(stack, renewal.JobId, renewalToken, cancellationToken).ConfigureAwait(true)).ShouldBe(1);
        var verificationToken = Guid.NewGuid();
        (await ForgeJobLeaseAsync(stack, verificationJobId, verificationToken, cancellationToken).ConfigureAwait(true)).ShouldBe(1);

        var read = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fenced = HoldPaymentFenceThroughCommitAsync(
            stack,
            dataSource,
            billing,
            billingOrder,
            tenantId,
            checkout.OrderId,
            renewal.JobId,
            renewalToken,
            read,
            release,
            cancellationToken);
        try
        {
            await read.Task.WaitAsync(TimeSpan.FromSeconds(60), cancellationToken).ConfigureAwait(true);
            await using var contender = await OrderPaymentFence.TryAcquireAsync(dataSource, tenantId, checkout.OrderId, cancellationToken).ConfigureAwait(true);
            contender.IsHeld.ShouldBeFalse("An independently leased verification job must not enter a fenced order.");

            await using var otherTenant = await OrderPaymentFence.TryAcquireAsync(
                dataSource,
                Guid.NewGuid().ToString("D"),
                checkout.OrderId,
                cancellationToken).ConfigureAwait(true);
            otherTenant.IsHeld.ShouldBeTrue("The payment fence is scoped to one tenant and order.");
        }
        finally
        {
            _ = release.TrySetResult();
            await fenced.ConfigureAwait(true);
        }

        await using var reacquired = await OrderPaymentFence.TryAcquireAsync(dataSource, tenantId, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        reacquired.IsHeld.ShouldBeTrue("The committed payment job must release the order fence.");

        (await Db.TimestampAsync(
            connectionString,
            """SELECT "PaidThrough" FROM orders."Orders" WHERE "Id" = $1""",
            cancellationToken,
            checkout.OrderId).ConfigureAwait(true)).ShouldBeNull();
        (await Db.ScalarAsync(
            connectionString,
            """SELECT "PaymentStatus" FROM orders."Orders" WHERE "Id" = $1""",
            cancellationToken,
            checkout.OrderId).ConfigureAwait(true)).ShouldBe((long)PaymentStatus.Pending);

        var reversed = await ProviderReconciliationLeaseTestHelpers.OrderSnapshotAsync(dataSource, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        var replayed = await ProviderReconciliationLeaseTestHelpers.InvokeOrdersAsync(
            stack,
            tenantId,
            new ApplyPaymentSnapshotCommand(tenantId, checkout.OrderId, verificationJobId, verificationToken, paidSnapshot)
            {
                RetrySeconds = 300,
            },
            cancellationToken).ConfigureAwait(true);
        replayed.IsError.ShouldBeFalse();
        replayed.Value.ShouldBeTrue();
        (await ProviderReconciliationLeaseTestHelpers.OrderSnapshotAsync(dataSource, checkout.OrderId, cancellationToken).ConfigureAwait(true)).ShouldBe(reversed);
        (await Db.ScalarAsync(
            connectionString,
            """SELECT "Status" FROM orders."ReconciliationJobs" WHERE "Id" = $1""",
            cancellationToken,
            verificationJobId).ConfigureAwait(true)).ShouldBe((long)ReconciliationStatus.Pending);
        (await Db.ScalarAsync(
            connectionString,
            """SELECT count(*) FROM orders."ReconciliationJobs" WHERE "Id" = $1 AND "LeaseToken" IS NULL AND "CompletedAt" IS NULL AND "DueAt" > now()""",
            cancellationToken,
            verificationJobId).ConfigureAwait(true)).ShouldBe(1);

        await BoundedWait.UntilAsync(
            async probe =>
            {
                var verification = await CommerceFlow.VerifyAsync(
                    stack,
                    document,
                    keycloak.CustomerA.TenantId,
                    checkout.SubscriptionId,
                    probe).ConfigureAwait(true);
                return !verification.Valid;
            },
            TimeSpan.FromSeconds(30),
            "The reverted payment did not revoke the previously active license.",
            cancellationToken).ConfigureAwait(true);
        var revoked = await CommerceFlow.VerifyAsync(
            stack,
            document,
            keycloak.CustomerA.TenantId,
            checkout.SubscriptionId,
            cancellationToken).ConfigureAwait(true);
        revoked.Rejection.ShouldBe(Teck.Cloud.Commerce.Licensing.V2.RejectionCode.Revoked);
        var nextDesired = await CommerceFlow.DesiredRevisionAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        nextDesired.ShouldBeGreaterThan(desired);
        var miss = await CommerceFlow.GetCurrentLicenseMissAsync(
            stack,
            keycloak.CustomerA.TenantId,
            checkout.OrderId,
            checkout.SubscriptionId,
            nextDesired,
            cancellationToken).ConfigureAwait(true);
        miss.StatusCode.ShouldBe(StatusCode.NotFound);
    }

    /// <summary>A renewal job stays pending when funding is refunded while a renewal invoice remains open.</summary>
    /// <returns>The open-renewal reschedule assertion task.</returns>
    [Fact]
    public async Task RenewalJobReschedulesWhenFundingRefundLeavesOpenRenewal()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var stack = await keycloak.StackAsync(cancellationToken).ConfigureAwait(true);
        var order = await ProviderReconciliationLeaseTestHelpers.SettleOrderAsync(keycloak, stack, cancellationToken).ConfigureAwait(true);
        await AwaitNoPendingVerificationAsync(stack, order.OrderId, cancellationToken).ConfigureAwait(true);
        var connectionString = stack.Postgres.Orders.ConnectionString;
        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        await BoundedWait.UntilAsync(
            probe => ProviderReconciliationLeaseTestHelpers.HasPendingRenewalAsync(dataSource, order.OrderId, probe),
            TimeSpan.FromSeconds(30),
            "The paid order did not persist its renewal job.",
            cancellationToken).ConfigureAwait(true);
        var renewal = await ProviderReconciliationLeaseTestHelpers.ReadRenewalAsync(dataSource, order.OrderId, cancellationToken).ConfigureAwait(true);
        var periodEnd = stack.Stripe.State(order.OrderId).PeriodEnd;
        _ = periodEnd.ShouldNotBeNull();
        stack.Stripe.OpenLatestRenewal(
            order.OrderId,
            periodEnd.Value,
            periodEnd.Value.AddMonths(1),
            periodEnd.Value,
            periodEnd.Value.AddMonths(1));
        stack.Stripe.SetRefunded(order.OrderId, refunded: true);
        var scope = stack.Orders.Application.Services.CreateAsyncScope();
        await using var scopeLifetime = scope.ConfigureAwait(true);
        var billing = scope.ServiceProvider.GetRequiredService<ICommerceBilling>();
        var facts = await new OrderWorkStore(dataSource).LoadAsync(order.TenantId, order.OrderId, cancellationToken).ConfigureAwait(true);
        _ = facts.ShouldNotBeNull();
        var snapshot = await billing.ReconcileAsync(ToBillingOrder(facts), cancellationToken).ConfigureAwait(true);
        snapshot.Status.ShouldBe(BillingEvidenceStatus.Refunded);
        snapshot.HasOpenRenewal.ShouldBeTrue();
        var leaseToken = Guid.NewGuid();
        (await ForgeJobLeaseAsync(stack, renewal.JobId, leaseToken, cancellationToken).ConfigureAwait(true)).ShouldBe(1);
        const int retrySeconds = 300;
        var before = DateTimeOffset.UtcNow;
        var applied = await ProviderReconciliationLeaseTestHelpers.InvokeOrdersAsync(
            stack,
            order.TenantId,
            new ApplyPaymentSnapshotCommand(order.TenantId, order.OrderId, renewal.JobId, leaseToken, snapshot) { RetrySeconds = retrySeconds },
            cancellationToken).ConfigureAwait(true);
        var after = DateTimeOffset.UtcNow;
        applied.IsError.ShouldBeFalse();
        applied.Value.ShouldBeTrue();
        var persistedDueAt = await Db.TimestampAsync(
            connectionString,
            """SELECT "DueAt" FROM orders."ReconciliationJobs" WHERE "Id" = $1""",
            cancellationToken,
            renewal.JobId).ConfigureAwait(true);
        _ = persistedDueAt.ShouldNotBeNull();
        persistedDueAt.Value.ShouldBeGreaterThanOrEqualTo(before.AddSeconds(retrySeconds - 1));
        persistedDueAt.Value.ShouldBeLessThanOrEqualTo(after.AddSeconds(retrySeconds + 1));
        persistedDueAt.Value.ShouldBeLessThan(renewal.DueAt);
        (await Db.ScalarAsync(
            connectionString,
            """SELECT count(*) FROM orders."ReconciliationJobs" WHERE "Id" = $1 AND "Status" = 1 AND "LeaseToken" IS NULL AND "LeaseUntil" IS NULL AND "CompletedAt" IS NULL AND "DueAt" > now()""",
            cancellationToken,
            renewal.JobId).ConfigureAwait(true)).ShouldBe(1);
        (await Db.TimestampAsync(
            connectionString,
            """SELECT "PaidThrough" FROM orders."Orders" WHERE "Id" = $1""",
            cancellationToken,
            order.OrderId).ConfigureAwait(true)).ShouldBeNull();
    }

    /// <summary>A stale observation reschedules its own job and leaves receipts actionable.</summary>
    /// <returns>The stale-settlement assertion task.</returns>
    [Fact]
    public async Task StalePaymentObservationLeavesVerificationJobAndReceiptsActionable()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var stack = await keycloak.StackAsync(cancellationToken).ConfigureAwait(true);
        var connectionString = stack.Postgres.Orders.ConnectionString;
        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        var order = await ProviderReconciliationLeaseTestHelpers.SettleOrderAsync(keycloak, stack, cancellationToken).ConfigureAwait(true);
        await AwaitNoPendingVerificationAsync(stack, order.OrderId, cancellationToken).ConfigureAwait(true);
        var verificationJobId = await EnsurePendingVerificationJobAsync(stack, order.TenantId, order.OrderId, cancellationToken).ConfigureAwait(true);
        var receiptId = await InsertReceivedReceiptAsync(stack, order.TenantId, order.OrderId, cancellationToken).ConfigureAwait(true);
        var token = Guid.NewGuid();
        (await ForgeJobLeaseAsync(stack, verificationJobId, token, cancellationToken).ConfigureAwait(true)).ShouldBe(1);
        var facts = await new OrderWorkStore(dataSource).LoadAsync(order.TenantId, order.OrderId, cancellationToken).ConfigureAwait(true);
        _ = facts.ShouldNotBeNull();
        var observed = await Db.TimestampAsync(
            connectionString,
            """SELECT "PaymentObservedAt" FROM orders."Orders" WHERE "Id" = $1""",
            cancellationToken,
            order.OrderId).ConfigureAwait(true);
        _ = observed.ShouldNotBeNull();
        var before = await ProviderReconciliationLeaseTestHelpers.OrderSnapshotAsync(dataSource, order.OrderId, cancellationToken).ConfigureAwait(true);
        var provider = stack.Stripe.State(order.OrderId);
        var stale = new BillingReconciliation(
            BillingEvidenceStatus.Paid,
            BillingProviderMode.Test,
            StripeProviderFixture.AccountId,
            provider.SessionId,
            provider.SubscriptionId,
            InvoiceId: null,
            ChargeId: null,
            PaymentIntentId: null,
            PaidPeriodStart: null,
            PaidPeriodEnd: facts.PaidThrough,
            AmountPaidMinor: null,
            Currency: null,
            VerifiedAtUtc: observed.Value.AddSeconds(-1),
            FailureCode: null);

        var applied = await ProviderReconciliationLeaseTestHelpers.InvokeOrdersAsync(
            stack,
            order.TenantId,
            new ApplyPaymentSnapshotCommand(order.TenantId, order.OrderId, verificationJobId, token, stale)
            {
                ReceiptIds = [receiptId],
                RetrySeconds = 300,
            },
            cancellationToken).ConfigureAwait(true);
        applied.IsError.ShouldBeFalse();
        applied.Value.ShouldBeTrue();
        (await ProviderReconciliationLeaseTestHelpers.OrderSnapshotAsync(dataSource, order.OrderId, cancellationToken).ConfigureAwait(true)).ShouldBe(before);
        (await Db.ScalarAsync(
            connectionString,
            """SELECT "Status" FROM orders."ProviderEventReceipts" WHERE "Id" = $1""",
            cancellationToken,
            receiptId).ConfigureAwait(true)).ShouldBe((long)ProviderReceiptStatus.Received);
        (await Db.ScalarAsync(
            connectionString,
            """SELECT count(*) FROM orders."ProviderEventReceipts" WHERE "Id" = $1 AND "ProcessedAt" IS NULL AND "LastErrorCategory" IS NULL""",
            cancellationToken,
            receiptId).ConfigureAwait(true)).ShouldBe(1);
        (await Db.ScalarAsync(
            connectionString,
            """SELECT "Status" FROM orders."ReconciliationJobs" WHERE "Id" = $1""",
            cancellationToken,
            verificationJobId).ConfigureAwait(true)).ShouldBe((long)ReconciliationStatus.Pending);
        (await Db.ScalarAsync(
            connectionString,
            """SELECT count(*) FROM orders."ReconciliationJobs" WHERE "Id" = $1 AND "LeaseToken" IS NULL AND "CompletedAt" IS NULL AND "DueAt" > now()""",
            cancellationToken,
            verificationJobId).ConfigureAwait(true)).ShouldBe(1);
    }

    /// <summary>A fence-required command cannot settle a superseded payment attempt.</summary>
    /// <returns>The superseded-fence assertion task.</returns>
    [Fact]
    public async Task FenceRequiredCommandRejectsSupersededPaymentFence()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var stack = await keycloak.StackAsync(cancellationToken).ConfigureAwait(true);
        var connectionString = stack.Postgres.Orders.ConnectionString;
        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        var order = await ProviderReconciliationLeaseTestHelpers.SettleOrderAsync(keycloak, stack, cancellationToken).ConfigureAwait(true);
        await AwaitNoPendingVerificationAsync(stack, order.OrderId, cancellationToken).ConfigureAwait(true);
        var jobId = await EnsurePendingVerificationJobAsync(stack, order.TenantId, order.OrderId, cancellationToken).ConfigureAwait(true);
        var receiptId = await InsertReceivedReceiptAsync(stack, order.TenantId, order.OrderId, cancellationToken).ConfigureAwait(true);
        var leaseToken = Guid.NewGuid();
        (await ForgeJobLeaseAsync(stack, jobId, leaseToken, cancellationToken).ConfigureAwait(true)).ShouldBe(1);
        var facts = await new OrderWorkStore(dataSource).LoadAsync(order.TenantId, order.OrderId, cancellationToken).ConfigureAwait(true);
        _ = facts.ShouldNotBeNull();
        var observed = await Db.TimestampAsync(
            connectionString,
            """SELECT "PaymentObservedAt" FROM orders."Orders" WHERE "Id" = $1""",
            cancellationToken,
            order.OrderId).ConfigureAwait(true);
        _ = observed.ShouldNotBeNull();
        var before = await ProviderReconciliationLeaseTestHelpers.OrderSnapshotAsync(dataSource, order.OrderId, cancellationToken).ConfigureAwait(true);
        _ = await ExecuteAsync(
            stack,
            """WITH advanced AS (UPDATE orders."Orders" SET "PaymentFenceVersion" = "PaymentFenceVersion" + 1 WHERE "Id" = $1 RETURNING 1) SELECT count(*) FROM advanced""",
            cancellationToken,
            order.OrderId).ConfigureAwait(true);
        var provider = stack.Stripe.State(order.OrderId);
        var superseding = new BillingReconciliation(
            BillingEvidenceStatus.Paid,
            BillingProviderMode.Test,
            StripeProviderFixture.AccountId,
            provider.SessionId,
            provider.SubscriptionId,
            InvoiceId: null,
            ChargeId: null,
            PaymentIntentId: null,
            PaidPeriodStart: null,
            PaidPeriodEnd: observed.Value.AddMonths(1),
            AmountPaidMinor: null,
            Currency: null,
            VerifiedAtUtc: observed.Value.AddMinutes(1),
            FailureCode: null);
        var applied = await ProviderReconciliationLeaseTestHelpers.InvokeOrdersAsync(
            stack,
            order.TenantId,
            new ApplyPaymentSnapshotCommand(order.TenantId, order.OrderId, jobId, leaseToken, superseding)
            {
                ReceiptIds = [receiptId],
                RetrySeconds = 300,
                RequirePaymentFence = true,
                ExpectedPaymentObservedAt = observed,
                ExpectedPaymentFenceVersion = facts.PaymentFenceVersion,
            },
            cancellationToken).ConfigureAwait(true);
        applied.IsError.ShouldBeFalse();
        applied.Value.ShouldBeTrue();
        (await ProviderReconciliationLeaseTestHelpers.OrderSnapshotAsync(dataSource, order.OrderId, cancellationToken).ConfigureAwait(true)).ShouldBe(before);
        (await Db.ScalarAsync(
            connectionString,
            """SELECT count(*) FROM orders."ProviderEventReceipts" WHERE "Id" = $1 AND "Status" = 1 AND "ProcessedAt" IS NULL""",
            cancellationToken,
            receiptId).ConfigureAwait(true)).ShouldBe(1);
        (await Db.ScalarAsync(
            connectionString,
            """SELECT count(*) FROM orders."ReconciliationJobs" WHERE "Id" = $1 AND "Status" = 1 AND "LeaseToken" IS NULL AND "DueAt" > now()""",
            cancellationToken,
            jobId).ConfigureAwait(true)).ShouldBe(1);
    }

    /// <summary>A claimed snapshot for another account, mode or account-less evidence never mutates payment state.</summary>
    /// <returns>The account-and-mode binding assertion task.</returns>
    [Fact]
    public async Task MismatchedProviderAccountOrModeNeverMutatesPaymentState()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var stack = await keycloak.StackAsync(cancellationToken).ConfigureAwait(true);
        var connectionString = stack.Postgres.Orders.ConnectionString;
        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        var order = await ProviderReconciliationLeaseTestHelpers.SettleOrderAsync(keycloak, stack, cancellationToken).ConfigureAwait(true);
        await AwaitNoPendingVerificationAsync(stack, order.OrderId, cancellationToken).ConfigureAwait(true);
        var jobId = await EnsurePendingVerificationJobAsync(stack, order.TenantId, order.OrderId, cancellationToken).ConfigureAwait(true);
        var receiptId = await InsertReceivedReceiptAsync(stack, order.TenantId, order.OrderId, cancellationToken).ConfigureAwait(true);
        var leaseToken = Guid.NewGuid();
        (await ForgeJobLeaseAsync(stack, jobId, leaseToken, cancellationToken).ConfigureAwait(true)).ShouldBe(1);
        var observed = await Db.TimestampAsync(
            connectionString,
            """SELECT "PaymentObservedAt" FROM orders."Orders" WHERE "Id" = $1""",
            cancellationToken,
            order.OrderId).ConfigureAwait(true);
        _ = observed.ShouldNotBeNull();
        var before = await ProviderReconciliationLeaseTestHelpers.OrderSnapshotAsync(dataSource, order.OrderId, cancellationToken).ConfigureAwait(true);
        var provider = stack.Stripe.State(order.OrderId);
        var valid = new BillingReconciliation(
            BillingEvidenceStatus.Paid,
            BillingProviderMode.Test,
            StripeProviderFixture.AccountId,
            provider.SessionId,
            provider.SubscriptionId,
            InvoiceId: null,
            ChargeId: null,
            PaymentIntentId: null,
            PaidPeriodStart: null,
            PaidPeriodEnd: observed.Value.AddMonths(2),
            AmountPaidMinor: null,
            Currency: null,
            VerifiedAtUtc: observed.Value.AddMinutes(1),
            FailureCode: null);

        foreach (var rejected in new[]
                 {
                     valid with { AccountId = "acct_other_fixture" },
                     valid with { AccountId = null },
                     valid with { Mode = BillingProviderMode.Live },
                 })
        {
            var applied = await ProviderReconciliationLeaseTestHelpers.InvokeOrdersAsync(
                stack,
                order.TenantId,
                new ApplyPaymentSnapshotCommand(order.TenantId, order.OrderId, jobId, leaseToken, rejected) { RetrySeconds = 300 },
                cancellationToken).ConfigureAwait(true);
            applied.IsError.ShouldBeFalse();
            applied.Value.ShouldBeFalse();
            (await ProviderReconciliationLeaseTestHelpers.OrderSnapshotAsync(dataSource, order.OrderId, cancellationToken).ConfigureAwait(true)).ShouldBe(before);
        }

        (await Db.TextAsync(
            connectionString,
            """SELECT "ProviderAccountId" FROM orders."Orders" WHERE "Id" = $1""",
            cancellationToken,
            order.OrderId).ConfigureAwait(true)).ShouldBe(StripeProviderFixture.AccountId);
        (await Db.ScalarAsync(
            connectionString,
            """SELECT count(*) FROM orders."ProviderEventReceipts" WHERE "Id" = $1 AND "Status" = 1 AND "ProcessedAt" IS NULL""",
            cancellationToken,
            receiptId).ConfigureAwait(true)).ShouldBe(1);
    }

    /// <summary>An upgraded legacy binding without expiry is backfilled once and refreshed in place.</summary>
    /// <returns>The upgrade replay assertion task.</returns>
    [Fact]
    public async Task LegacyBoundSessionsWithoutExpiryRefreshAfterMigrationBackfill()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var stack = await CommerceStack.StartAsync(keycloak, cancellationToken).ConfigureAwait(true);
        var token = (await keycloak.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true)).AccessToken;
        using var customer = new CommerceHttp(stack.CustomerGatewayAddress);
        var connectionString = stack.Postgres.Orders.ConnectionString;
        var retained = await CreateOrderAsync(customer, token, cancellationToken).ConfigureAwait(true);
        var replaced = await CreateOrderAsync(customer, token, cancellationToken).ConfigureAwait(true);
        var retainedSession = await AwaitBoundProviderSessionAsync(stack, retained.OrderId, cancellationToken).ConfigureAwait(true);
        var replacedSession = await AwaitBoundProviderSessionAsync(stack, replaced.OrderId, cancellationToken).ConfigureAwait(true);
        await AwaitStoredCheckoutExpiryAsync(stack, retained.OrderId, cancellationToken).ConfigureAwait(true);
        await AwaitStoredCheckoutExpiryAsync(stack, replaced.OrderId, cancellationToken).ConfigureAwait(true);
        var retainedUrl = await Db.TextAsync(
            connectionString,
            """SELECT "CheckoutUrl" FROM orders."Orders" WHERE "Id" = $1""",
            cancellationToken,
            retained.OrderId).ConfigureAwait(true);
        retainedUrl.ShouldNotBeNullOrWhiteSpace();
        await stack.StopOrdersAsync(cancellationToken).ConfigureAwait(true);
        var staleUrl = "https://checkout.stripe.test/c/pay/legacy-" + replaced.OrderId.ToString("N");
        (await ExecuteAsync(
            stack,
            """WITH legacy AS (UPDATE orders."Orders" SET "CheckoutExpiresAt" = NULL WHERE "Id" = $1 RETURNING 1) SELECT count(*) FROM legacy""",
            cancellationToken,
            retained.OrderId).ConfigureAwait(true)).ShouldBe(1);
        (await ExecuteAsync(
            stack,
            """WITH legacy AS (UPDATE orders."Orders" SET "CheckoutExpiresAt" = NULL, "CheckoutUrl" = $2 WHERE "Id" = $1 RETURNING 1) SELECT count(*) FROM legacy""",
            cancellationToken,
            replaced.OrderId,
            staleUrl).ConfigureAwait(true)).ShouldBe(1);

        // The retained order keeps a pending checkout job so the backfill must dedupe.
        (await ExecuteAsync(
            stack,
            """WITH requeued AS (UPDATE orders."ReconciliationJobs" SET "Status" = 1, "DueAt" = now() + interval '1 hour', "LeaseToken" = NULL, "LeaseUntil" = NULL, "CompletedAt" = NULL WHERE "OrderId" = $1 AND "Kind" = 1 AND "IsDeleted" = FALSE RETURNING 1) SELECT count(*) FROM requeued""",
            cancellationToken,
            retained.OrderId).ConfigureAwait(true)).ShouldBe(1);

        // The replaced order has no pending checkout job, so the backfill must insert one.
        _ = await ExecuteAsync(
            stack,
            """WITH cleared AS (DELETE FROM orders."ReconciliationJobs" WHERE "OrderId" = $1 AND "Kind" = 1 RETURNING 1) SELECT count(*) FROM cleared""",
            cancellationToken,
            replaced.OrderId).ConfigureAwait(true);

        // Replay the migration against the populated database that predates it.
        (await ExecuteAsync(
            stack,
            """WITH removed AS (DELETE FROM "__EFMigrationsHistory" WHERE "MigrationId" = $1 RETURNING 1) SELECT count(*) FROM removed""",
            cancellationToken,
            "20261201000000_BackfillBoundCheckoutReconciliation").ConfigureAwait(true)).ShouldBe(1);
        await MigrateAndStartOrdersAsync(stack, cancellationToken).ConfigureAwait(true);

        (await Db.ScalarAsync(
            connectionString,
            """SELECT count(*) FROM orders."ReconciliationJobs" WHERE "OrderId" = $1 AND "Kind" = 1 AND "IsDeleted" = FALSE""",
            cancellationToken,
            retained.OrderId).ConfigureAwait(true)).ShouldBe(1);
        (await Db.ScalarAsync(
            connectionString,
            """SELECT count(*) FROM orders."ReconciliationJobs" WHERE "OrderId" = $1 AND "Kind" = 1 AND "IsDeleted" = FALSE""",
            cancellationToken,
            replaced.OrderId).ConfigureAwait(true)).ShouldBe(1);

        _ = await ExecuteAsync(
            stack,
            """WITH due AS (UPDATE orders."ReconciliationJobs" SET "DueAt" = now(), "LeaseToken" = NULL, "LeaseUntil" = NULL WHERE "OrderId" IN ($1, $2) AND "Kind" = 1 AND "Status" = 1 RETURNING 1) SELECT count(*) FROM due""",
            cancellationToken,
            retained.OrderId,
            replaced.OrderId).ConfigureAwait(true);
        await BoundedWait.UntilAsync(
            async probe => await Db.ScalarAsync(
                connectionString,
                """SELECT count(*) FROM orders."Orders" WHERE "Id" IN ($1, $2) AND "CheckoutExpiresAt" IS NOT NULL""",
                probe,
                retained.OrderId,
                replaced.OrderId).ConfigureAwait(true) == 2,
            TimeSpan.FromSeconds(90),
            "The legacy bound sessions were not refreshed with a provider expiry.",
            cancellationToken).ConfigureAwait(true);

        (await Db.TextAsync(
            connectionString,
            """SELECT "CheckoutUrl" FROM orders."Orders" WHERE "Id" = $1""",
            cancellationToken,
            retained.OrderId).ConfigureAwait(true)).ShouldBe(retainedUrl);
        var refreshedUrl = await Db.TextAsync(
            connectionString,
            """SELECT "CheckoutUrl" FROM orders."Orders" WHERE "Id" = $1""",
            cancellationToken,
            replaced.OrderId).ConfigureAwait(true);
        refreshedUrl.ShouldBe("https://checkout.stripe.test/c/pay/" + replacedSession);
        refreshedUrl.ShouldNotBe(staleUrl, StringComparer.Ordinal);
        (await Db.TextAsync(
            connectionString,
            """SELECT "CheckoutProviderSessionId" FROM orders."Orders" WHERE "Id" = $1""",
            cancellationToken,
            retained.OrderId).ConfigureAwait(true)).ShouldBe(retainedSession);
        (await Db.TextAsync(
            connectionString,
            """SELECT "CheckoutProviderSessionId" FROM orders."Orders" WHERE "Id" = $1""",
            cancellationToken,
            replaced.OrderId).ConfigureAwait(true)).ShouldBe(replacedSession);
        stack.Stripe.CreateCount(retained.OrderId).ShouldBe(1);
        stack.Stripe.CreateCount(replaced.OrderId).ShouldBe(1);
        (await Db.ScalarAsync(
            connectionString,
            """SELECT count(*) FROM orders."ReconciliationJobs" WHERE "OrderId" IN ($1, $2) AND "Kind" = 1 AND "Status" = 1""",
            cancellationToken,
            retained.OrderId,
            replaced.OrderId).ConfigureAwait(true)).ShouldBe(0);
    }

    /// <summary>An expired legacy binding is refreshed to a clear, non-payable URL.</summary>
    /// <returns>The expired-binding assertion task.</returns>
    [Fact]
    public async Task ExpiredLegacyBoundSessionClearsStaleUrlAfterBackfill()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var stack = await CommerceStack.StartAsync(keycloak, cancellationToken).ConfigureAwait(true);
        var token = (await keycloak.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true)).AccessToken;
        using var customer = new CommerceHttp(stack.CustomerGatewayAddress);
        var connectionString = stack.Postgres.Orders.ConnectionString;
        var checkout = await CreateOrderAsync(customer, token, cancellationToken).ConfigureAwait(true);
        var boundSession = await AwaitBoundProviderSessionAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        await AwaitStoredCheckoutExpiryAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);

        await stack.StopOrdersAsync(cancellationToken).ConfigureAwait(true);
        stack.Stripe.SetSessionExpired(checkout.OrderId);
        var staleUrl = "https://checkout.stripe.test/c/pay/expired-" + checkout.OrderId.ToString("N");
        (await ExecuteAsync(
            stack,
            """WITH legacy AS (UPDATE orders."Orders" SET "CheckoutExpiresAt" = NULL, "CheckoutUrl" = $2 WHERE "Id" = $1 RETURNING 1) SELECT count(*) FROM legacy""",
            cancellationToken,
            checkout.OrderId,
            staleUrl).ConfigureAwait(true)).ShouldBe(1);
        (await ExecuteAsync(
            stack,
            """WITH cleared AS (DELETE FROM orders."ReconciliationJobs" WHERE "OrderId" = $1 AND "Kind" = 1 RETURNING 1) SELECT count(*) FROM cleared""",
            cancellationToken,
            checkout.OrderId).ConfigureAwait(true)).ShouldBe(1);

        // Replay the migration against the populated database that predates it.
        (await ExecuteAsync(
            stack,
            """WITH removed AS (DELETE FROM "__EFMigrationsHistory" WHERE "MigrationId" = $1 RETURNING 1) SELECT count(*) FROM removed""",
            cancellationToken,
            "20261201000000_BackfillBoundCheckoutReconciliation").ConfigureAwait(true)).ShouldBe(1);
        await MigrateAndStartOrdersAsync(stack, cancellationToken).ConfigureAwait(true);

        await BoundedWait.UntilAsync(
            async probe => await Db.ScalarAsync(
                connectionString,
                """SELECT count(*) FROM orders."ReconciliationJobs" WHERE "OrderId" = $1 AND "Kind" = 1 AND "Status" = 2""",
                probe,
                checkout.OrderId).ConfigureAwait(true) == 1,
            TimeSpan.FromSeconds(90),
            "The expired legacy binding was not refreshed by the backfilled checkout job.",
            cancellationToken).ConfigureAwait(true);

        (await Db.TextAsync(
            connectionString,
            """SELECT "CheckoutUrl" FROM orders."Orders" WHERE "Id" = $1""",
            cancellationToken,
            checkout.OrderId).ConfigureAwait(true)).ShouldBeNull();
        (await Db.TimestampAsync(
            connectionString,
            """SELECT "CheckoutExpiresAt" FROM orders."Orders" WHERE "Id" = $1""",
            cancellationToken,
            checkout.OrderId).ConfigureAwait(true)).ShouldBeNull();
        (await Db.TextAsync(
            connectionString,
            """SELECT "CheckoutProviderSessionId" FROM orders."Orders" WHERE "Id" = $1""",
            cancellationToken,
            checkout.OrderId).ConfigureAwait(true)).ShouldBe(boundSession);
        stack.Stripe.CreateCount(checkout.OrderId).ShouldBe(1);

        // Refresh the same expired binding after its stale checkout details have already been cleared.
        (await ExecuteAsync(
            stack,
            """WITH requeued AS (UPDATE orders."ReconciliationJobs" SET "Status" = 1, "DueAt" = now(), "LeaseToken" = NULL, "LeaseUntil" = NULL, "CompletedAt" = NULL WHERE "OrderId" = $1 AND "Kind" = 1 AND "Status" = 2 AND "IsDeleted" = FALSE RETURNING 1) SELECT count(*) FROM requeued""",
            cancellationToken,
            checkout.OrderId).ConfigureAwait(true)).ShouldBe(1);
        await BoundedWait.UntilAsync(
            async probe => await Db.ScalarAsync(
                connectionString,
                """SELECT count(*) FROM orders."ReconciliationJobs" WHERE "OrderId" = $1 AND "Kind" = 1 AND "Status" = 2""",
                probe,
                checkout.OrderId).ConfigureAwait(true) == 1,
            TimeSpan.FromSeconds(90),
            "The requeued checkout job did not complete the unchanged expired binding refresh.",
            cancellationToken).ConfigureAwait(true);

        (await Db.TextAsync(
            connectionString,
            """SELECT "CheckoutUrl" FROM orders."Orders" WHERE "Id" = $1""",
            cancellationToken,
            checkout.OrderId).ConfigureAwait(true)).ShouldBeNull();
        (await Db.TimestampAsync(
            connectionString,
            """SELECT "CheckoutExpiresAt" FROM orders."Orders" WHERE "Id" = $1""",
            cancellationToken,
            checkout.OrderId).ConfigureAwait(true)).ShouldBeNull();
        (await Db.TextAsync(
            connectionString,
            """SELECT "CheckoutProviderSessionId" FROM orders."Orders" WHERE "Id" = $1""",
            cancellationToken,
            checkout.OrderId).ConfigureAwait(true)).ShouldBe(boundSession);
        stack.Stripe.CreateCount(checkout.OrderId).ShouldBe(1);
    }

#pragma warning restore MA0051
#pragma warning disable SA1202 // Scenario helpers sit beside the tests that use them.
    private static async Task MigrateAndStartOrdersAsync(CommerceStack stack, CancellationToken cancellationToken)
    {
        const string history = """SELECT xmin::text FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261217000000_AddOrdersMessagingCompatibility'""";
        var connection = stack.Postgres.Orders.ConnectionString;
        var messagingRow = await Db.TextAsync(connection, history, cancellationToken).ConfigureAwait(true);
        messagingRow.ShouldNotBeNullOrEmpty();
        await stack.MigrateOrdersAsync(cancellationToken).ConfigureAwait(true);
        (await Db.TextAsync(connection, history, cancellationToken).ConfigureAwait(true)).ShouldBe(messagingRow);
        await stack.StartOrdersAsync(cancellationToken).ConfigureAwait(true);
    }

    private static JsonObject BasketWrite(uint revision, string offerId) => new()
    {
        ["expectedRevision"] = revision,
        ["selection"] = new JsonObject { ["offerId"] = offerId, ["addOnCodes"] = new JsonArray() },
    };

    private static async Task<ApiResponse[]> RaceBasketWritesAsync(
        string connectionString,
        bool inserting,
        Func<string, Task<ApiResponse>> write,
        CancellationToken cancellationToken)
    {
        var locker = new NpgsqlConnection(connectionString);
        await using var lockerLifetime = locker.ConfigureAwait(true);
        await locker.OpenAsync(cancellationToken).ConfigureAwait(true);
        var transaction = await locker.BeginTransactionAsync(cancellationToken).ConfigureAwait(true);
        await using var transactionLifetime = transaction.ConfigureAwait(true);

        // SHARE allows the initial reads, but stalls both writes after the revision check.
        var command = new NpgsqlCommand("LOCK TABLE orders.\"Baskets\" IN SHARE MODE", locker, transaction);
        await using var commandLifetime = command.ConfigureAwait(true);
        _ = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(true);

        var shared = write(CommerceTestConfiguration.SharedOfferId);
        var dedicated = write(CommerceTestConfiguration.DedicatedOfferId);
        var responses = Task.WhenAll(shared, dedicated);
        var operation = inserting ? "INSERT" : "UPDATE";
        try
        {
            await BoundedWait.UntilAsync(
                async probe =>
                {
                    shared.IsCompleted.ShouldBeFalse("The shared writer must still be waiting for persistence.");
                    dedicated.IsCompleted.ShouldBeFalse("The dedicated writer must still be waiting for persistence.");
                    return await CountBlockedBasketWritesAsync(connectionString, locker.ProcessID, inserting, probe).ConfigureAwait(true) == 2;
                },
                TimeSpan.FromSeconds(7),
                $"Expected two basket {operation} attempts blocked by the test transaction.",
                cancellationToken).ConfigureAwait(true);
            shared.IsCompleted.ShouldBeFalse();
            dedicated.IsCompleted.ShouldBeFalse();
            Console.WriteLine($"basket conflict: {operation} blocked writers=2");
        }
        finally
        {
            try
            {
                await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(true);
            }
            finally
            {
                // Always drain the requests; preserve the observation error if the probe failed.
                await ((Task)responses).ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing);
            }
        }

        return await responses.ConfigureAwait(true);
    }

    private static Task<long> CountBlockedBasketWritesAsync(string connectionString, int lockerPid, bool inserting, CancellationToken cancellationToken)
    {
        const string query = "SELECT count(DISTINCT pid) FROM pg_stat_activity WHERE datname = current_database() AND state = 'active' " +
            "AND wait_event_type = 'Lock' AND $1 = ANY(pg_blocking_pids(pid)) AND ltrim(query) LIKE $2";
        return Db.ScalarAsync(
            connectionString,
            query,
            cancellationToken,
            lockerPid,
            inserting ? "INSERT INTO orders.\"Baskets\" %" : "UPDATE orders.\"Baskets\" %");
    }

    private static JsonNode AssertBasketWinner(ApiResponse[] results, uint revision)
    {
        var winnerIndex = results[0].Status == HttpStatusCode.OK ? 0 : 1;
        var winner = results[winnerIndex];
        winner.Status.ShouldBe(HttpStatusCode.OK, winner.Body);
        AssertMutationProblem(results[1 - winnerIndex], HttpStatusCode.Conflict, "stale_revision");
        var body = winner.Json();
        var expectedOffer = winnerIndex == 0 ? CommerceTestConfiguration.SharedOfferId : CommerceTestConfiguration.DedicatedOfferId;
        body["selection"]!["offerId"]!.GetValue<string>().ShouldBe(expectedOffer);
        body["selection"]!["addOnCodes"]!.AsArray().ShouldBeEmpty();
        body["revision"]!.GetValue<uint>().ShouldBe(revision);
        return body;
    }

    private static async Task<Guid> AssertCommittedBasketAsync(
        string connectionString,
        CustomerAccount account,
        JsonNode winner,
        CancellationToken cancellationToken)
    {
        var connection = new NpgsqlConnection(connectionString);
        await using var connectionLifetime = connection.ConfigureAwait(true);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(true);
        var command = new NpgsqlCommand(
            "SELECT \"Id\", \"OfferId\", \"AddOnCodesCsv\", \"TotalAmountMinor\", \"TotalCurrency\", \"Revision\", \"IsDeleted\" " +
            "FROM orders.\"Baskets\" WHERE \"TenantId\" = $1 AND \"SubjectId\" = $2",
            connection);
        await using var commandLifetime = command.ConfigureAwait(true);
        _ = command.Parameters.AddWithValue(account.TenantId.ToString("D"));
        _ = command.Parameters.AddWithValue(account.SubjectId);
        var row = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(true);
        await using var rowLifetime = row.ConfigureAwait(true);
        (await row.ReadAsync(cancellationToken).ConfigureAwait(true)).ShouldBeTrue("The winning basket must be committed.");
        var id = row.GetGuid(0);
        row.GetString(1).ShouldBe(winner["selection"]!["offerId"]!.GetValue<string>());
        row.GetString(2).ShouldBeEmpty();
        row.GetInt64(3).ShouldBe(winner["total"]!["amountMinor"]!.GetValue<long>());
        row.GetString(4).ShouldBe(winner["total"]!["currency"]!.GetValue<string>());
        row.GetInt64(5).ShouldBe(winner["revision"]!.GetValue<long>());
        row.GetBoolean(6).ShouldBeFalse();
        (await row.ReadAsync(cancellationToken).ConfigureAwait(true)).ShouldBeFalse("Only one basket row may exist for the subject.");
        return id;
    }

    private static void AssertMutationProblem(ApiResponse response, HttpStatusCode status, string code)
    {
        response.Status.ShouldBe(status, response.Body);
        response.Json()["code"]!.GetValue<string>().ShouldBe(code);
    }

    private static BillingOrder ToBillingOrder(OrderWorkFact facts) => new(
        Guid.Parse(facts.TenantId),
        facts.OrderId,
        facts.SubscriptionId,
        facts.OfferId,
        facts.Tier == (int)Tier.Dedicated ? "dedicated" : "shared",
        PriceSnapshot.Decode(facts.VerifiedPriceSnapshot),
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
        AttemptedAt = facts.CheckoutRecoveryWindowStart is { } start
            ? start.Add(Order.CheckoutAttemptLookback)
            : facts.LastCheckoutAttemptAt,
    };

    private static async Task HoldPaymentFenceThroughCommitAsync(
        CommerceStack stack,
        NpgsqlDataSource dataSource,
        ICommerceBilling billing,
        BillingOrder billingOrder,
        string tenantId,
        Guid orderId,
        Guid jobId,
        Guid leaseToken,
        TaskCompletionSource read,
        TaskCompletionSource release,
        CancellationToken cancellationToken)
    {
        var fence = await OrderPaymentFence.TryAcquireAsync(dataSource, tenantId, orderId, cancellationToken).ConfigureAwait(true);
        await using var fenceLifetime = fence.ConfigureAwait(true);
        fence.IsHeld.ShouldBeTrue("The first payment job must own the order fence.");
        var snapshot = await billing.ReconcileAsync(billingOrder, cancellationToken).ConfigureAwait(true);
        _ = read.TrySetResult();
        await release.Task.WaitAsync(cancellationToken).ConfigureAwait(true);
        var applied = await ProviderReconciliationLeaseTestHelpers.InvokeOrdersAsync(
            stack,
            tenantId,
            new ApplyPaymentSnapshotCommand(tenantId, orderId, jobId, leaseToken, snapshot) { RetrySeconds = 300 },
            cancellationToken).ConfigureAwait(true);
        applied.IsError.ShouldBeFalse();
        applied.Value.ShouldBeTrue();
    }

    private static Task AwaitNoPendingVerificationAsync(
        CommerceStack stack,
        Guid orderId,
        CancellationToken cancellationToken) =>
        BoundedWait.UntilAsync(
            async probe => await Db.ScalarAsync(
                stack.Postgres.Orders.ConnectionString,
                """SELECT count(*) FROM orders."ReconciliationJobs" WHERE "OrderId" = $1 AND "Kind" = 2 AND "Status" = 1""",
                probe,
                orderId).ConfigureAwait(true) == 0,
            TimeSpan.FromSeconds(30),
            "The paid order still had an in-flight verification job.",
            cancellationToken);

    private static async Task<Guid> EnsurePendingVerificationJobAsync(
        CommerceStack stack,
        string tenantId,
        Guid orderId,
        CancellationToken cancellationToken)
    {
        var existing = await Db.TextAsync(
            stack.Postgres.Orders.ConnectionString,
            """SELECT "Id"::text FROM orders."ReconciliationJobs" WHERE "TenantId" = $1 AND "OrderId" = $2 AND "Kind" = 2 AND "Status" = 1 AND "IsDeleted" = FALSE ORDER BY "DueAt" LIMIT 1""",
            cancellationToken,
            tenantId,
            orderId).ConfigureAwait(true);
        if (existing is not null)
        {
            _ = await ExecuteAsync(
                stack,
                """WITH parked AS (UPDATE orders."ReconciliationJobs" SET "DueAt" = now() + interval '1 hour', "LeaseToken" = NULL, "LeaseUntil" = NULL WHERE "Id" = $1 AND "Status" = 1 RETURNING 1) SELECT count(*) FROM parked""",
                cancellationToken,
                Guid.Parse(existing)).ConfigureAwait(true);
            return Guid.Parse(existing);
        }

        var jobId = Guid.NewGuid();
        var sql = string.Join(
            '\n',
            "WITH inserted AS (",
            "    INSERT INTO orders.\"ReconciliationJobs\"",
            "        (\"Id\", \"CreatedAt\", \"UpdatedOn\", \"IsDeleted\", \"TenantId\", \"OrderId\", \"Kind\", \"Status\", \"DueAt\", \"Attempts\")",
            "    VALUES ($1, now(), now(), FALSE, $2, $3, 2, 1, now() + interval '1 hour', 0)",
            "    RETURNING 1",
            ")",
            "SELECT count(*) FROM inserted");
        (await ExecuteAsync(stack, sql, cancellationToken, jobId, tenantId, orderId).ConfigureAwait(true)).ShouldBe(1);
        return jobId;
    }

    private static async Task<Guid> InsertReceivedReceiptAsync(
        CommerceStack stack,
        string tenantId,
        Guid orderId,
        CancellationToken cancellationToken)
    {
        var receiptId = Guid.NewGuid();
        var sql = string.Join(
            '\n',
            "WITH inserted AS (",
            "    INSERT INTO orders.\"ProviderEventReceipts\"",
            "        (\"Id\", \"CreatedAt\", \"UpdatedOn\", \"IsDeleted\", \"AccountId\", \"EventId\", \"EventType\", \"PayloadHash\", \"ReceivedAt\", \"Status\", \"Attempts\", \"OrderId\", \"TenantId\")",
            "    VALUES ($1, now(), now(), FALSE, $2, $3, 'checkout.session.completed', 'stale-observation', now(), 1, 0, $4, $5)",
            "    RETURNING 1",
            ")",
            "SELECT count(*) FROM inserted");
        (await ExecuteAsync(
            stack,
            sql,
            cancellationToken,
            receiptId,
            StripeProviderFixture.AccountId,
            "evt_stale_" + receiptId.ToString("N"),
            orderId,
            tenantId).ConfigureAwait(true)).ShouldBe(1);
        return receiptId;
    }

    private static Task AwaitStoredCheckoutExpiryAsync(
        CommerceStack stack,
        Guid orderId,
        CancellationToken cancellationToken) =>
        BoundedWait.UntilAsync(
            async probe => await Db.ScalarAsync(
                stack.Postgres.Orders.ConnectionString,
                """SELECT count(*) FROM orders."Orders" WHERE "Id" = $1 AND "CheckoutUrl" IS NOT NULL AND "CheckoutExpiresAt" IS NOT NULL""",
                probe,
                orderId).ConfigureAwait(true) == 1,
            TimeSpan.FromSeconds(30),
            "The binding did not persist the provider session expiry.",
            cancellationToken);

    private static async Task AssertNewerObservationWinsAsync(
        CommerceStack stack,
        NpgsqlDataSource dataSource,
        string tenantId,
        Guid orderId,
        Guid jobId,
        string sessionId,
        string subscriptionId,
        DateTimeOffset newerAt,
        CancellationToken cancellationToken)
    {
        var newerToken = Guid.NewGuid();
        (await ForgeJobLeaseAsync(stack, jobId, newerToken, cancellationToken).ConfigureAwait(true)).ShouldBe(1);
        var newer = new BillingReconciliation(
            BillingEvidenceStatus.Paid,
            BillingProviderMode.Test,
            StripeProviderFixture.AccountId,
            sessionId,
            subscriptionId,
            InvoiceId: null,
            ChargeId: null,
            PaymentIntentId: null,
            PaidPeriodStart: null,
            PaidPeriodEnd: newerAt.AddMonths(2),
            AmountPaidMinor: null,
            Currency: null,
            VerifiedAtUtc: newerAt,
            FailureCode: null);
        var applied = await ProviderReconciliationLeaseTestHelpers.InvokeOrdersAsync(
            stack,
            tenantId,
            new ApplyPaymentSnapshotCommand(tenantId, orderId, jobId, newerToken, newer) { RetrySeconds = 300 },
            cancellationToken).ConfigureAwait(true);
        applied.IsError.ShouldBeFalse();
        applied.Value.ShouldBeTrue();
        var committed = await PaymentFenceSnapshotAsync(dataSource, orderId, cancellationToken).ConfigureAwait(true);

        var olderToken = Guid.NewGuid();
        (await ForgeJobLeaseAsync(stack, jobId, olderToken, cancellationToken).ConfigureAwait(true)).ShouldBe(1);
        var older = newer with
        {
            PaidPeriodEnd = newerAt.AddMonths(1),
            VerifiedAtUtc = newerAt.AddSeconds(-1),
        };
        var replayed = await ProviderReconciliationLeaseTestHelpers.InvokeOrdersAsync(
            stack,
            tenantId,
            new ApplyPaymentSnapshotCommand(tenantId, orderId, jobId, olderToken, older) { RetrySeconds = 300 },
            cancellationToken).ConfigureAwait(true);
        replayed.IsError.ShouldBeFalse();
        replayed.Value.ShouldBeTrue();
        (await PaymentFenceSnapshotAsync(dataSource, orderId, cancellationToken).ConfigureAwait(true)).ShouldBe(committed);
        (await Db.ScalarAsync(
            stack.Postgres.Orders.ConnectionString,
            """SELECT "Status" FROM orders."ReconciliationJobs" WHERE "Id" = $1""",
            cancellationToken,
            jobId).ConfigureAwait(true)).ShouldBe((long)ReconciliationStatus.Pending);
    }

#pragma warning disable MA0051 // Recovery scenarios read as one ordered provider sequence.
    /// <summary>A partial filtered list still finds the verified candidate in the first chunk; a restart resumes the persisted cursor and candidate before binding once.</summary>
    /// <returns>The resumable-scan assertion task.</returns>
    [Fact]
    public async Task InconclusiveCheckoutRecoveryResumesAcrossRestartAndBindsOnce()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var stack = await keycloak.StackAsync(cancellationToken).ConfigureAwait(true);
        var token = (await keycloak.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true)).AccessToken;
        using var customer = new CommerceHttp(stack.CustomerGatewayAddress);
        var checkout = await CreateOrderAsync(customer, token, cancellationToken).ConfigureAwait(true);
        var connectionString = stack.Postgres.Orders.ConnectionString;
        var boundSession = await AwaitBoundProviderSessionAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        var subscriptionId = stack.Stripe.State(checkout.OrderId).SubscriptionId;

        // The partial filtered list forces the scan. The real session is the
        // newest window entry, so the first page verifies it while twelve hundred
        // older noise sessions keep the ten-page chunk from finishing the window.
        try
        {
            var targetCreated = DateTimeOffset.UtcNow;
            stack.Stripe.SetSessionCreated(checkout.OrderId, targetCreated);
            _ = stack.Stripe.SeedSessionPageNoise(checkout.OrderId, 1200, targetCreated.AddMinutes(-30));
            await ExpireCheckoutAndRequeueCreateAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);

            await BoundedWait.UntilAsync(
            async probe => await Db.TextAsync(
                connectionString,
                """SELECT "CheckoutRecoveryCursor" FROM orders."Orders" WHERE "Id" = $1""",
                probe,
                checkout.OrderId).ConfigureAwait(true) is not null,
            TimeSpan.FromSeconds(120),
            "The first recovery chunk did not persist its resumable cursor.",
            cancellationToken).ConfigureAwait(true);

            // The verified candidate and its known subscription survive the
            // interrupted chunk even though the filtered list stayed partial.
            var persistedCursor = await Db.TextAsync(
                connectionString,
                """SELECT "CheckoutRecoveryCursor" FROM orders."Orders" WHERE "Id" = $1""",
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true);
            persistedCursor.ShouldNotBeNullOrWhiteSpace();
            (await Db.TextAsync(
                connectionString,
                """SELECT "CheckoutRecoverySessionId" FROM orders."Orders" WHERE "Id" = $1""",
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true)).ShouldBe(boundSession);
            (await Db.TextAsync(
                connectionString,
                """SELECT "CheckoutRecoverySubscriptionId" FROM orders."Orders" WHERE "Id" = $1""",
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true)).ShouldBe(subscriptionId);
            (await Db.ScalarAsync(
                connectionString,
                """SELECT count(*) FROM orders."Orders" WHERE "Id" = $1 AND "CheckoutProviderSessionId" IS NULL""",
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true)).ShouldBe(1);
            (await Db.ScalarAsync(
                connectionString,
                """SELECT count(*) FROM orders."ReconciliationJobs" WHERE "OrderId" = $1 AND "Kind" = 1 AND "Status" = 1 AND "LeaseToken" IS NULL""",
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true)).ShouldBe(1);
            stack.Stripe.CreateCount(checkout.OrderId).ShouldBe(1);
            stack.Stripe.SessionCreateAttemptCount(checkout.OrderId).ShouldBe(1);
            stack.Stripe.SessionScanCursors()
                .Contains(persistedCursor["window:".Length..], StringComparer.Ordinal)
                .ShouldBeFalse();

            // Hiding search and completing the filtered list leaves lookup-only
            // scan recovery as the only path into the bound session.
            stack.Stripe.SetSubscriptionSearchHidden(checkout.OrderId);
            await stack.RestartOrdersAsync(cancellationToken).ConfigureAwait(true);
            _ = await ExecuteAsync(
                stack,
                """WITH due AS (UPDATE orders."ReconciliationJobs" SET "DueAt" = now(), "LeaseToken" = NULL, "LeaseUntil" = NULL WHERE "OrderId" = $1 AND "Kind" = 1 AND "Status" = 1 RETURNING 1) SELECT count(*) FROM due""",
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true);
            await BoundedWait.UntilAsync(
                async probe => string.Equals(
                    await Db.TextAsync(
                        connectionString,
                        """SELECT "CheckoutProviderSessionId" FROM orders."Orders" WHERE "Id" = $1""",
                        probe,
                        checkout.OrderId).ConfigureAwait(true),
                    boundSession,
                    StringComparison.Ordinal),
                TimeSpan.FromSeconds(120),
                "The restarted worker did not resume the fixed-window scan and bind the candidate.",
                cancellationToken).ConfigureAwait(true);

            // The restarted attempt requested the persisted cursor, and the
            // candidate was outside the remaining noise pages, so binding proves
            // the persisted candidate was used rather than rediscovered.
            stack.Stripe.SessionScanCursors()
                .Contains(persistedCursor["window:".Length..], StringComparer.Ordinal)
                .ShouldBeTrue();
            stack.Stripe.CreateCount(checkout.OrderId).ShouldBe(1);
            stack.Stripe.SessionCreateAttemptCount(checkout.OrderId).ShouldBe(1);
            (await Db.ScalarAsync(
                connectionString,
                """SELECT count(*) FROM orders."Orders" WHERE "Id" = $1 AND "CheckoutProviderSessionId" = $2""",
                cancellationToken,
                checkout.OrderId,
                boundSession).ConfigureAwait(true)).ShouldBe(1);
            (await Db.TextAsync(
                connectionString,
                """SELECT "CheckoutRecoveryCursor" FROM orders."Orders" WHERE "Id" = $1""",
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true)).ShouldBeNull();
            (await Db.TextAsync(
                connectionString,
                """SELECT "CheckoutRecoverySessionId" FROM orders."Orders" WHERE "Id" = $1""",
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true)).ShouldBeNull();
            (await Db.TextAsync(
                connectionString,
                """SELECT "CheckoutRecoverySubscriptionId" FROM orders."Orders" WHERE "Id" = $1""",
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true)).ShouldBeNull();
            (await Db.ScalarAsync(
                connectionString,
                """SELECT count(*) FROM orders."ReconciliationJobs" WHERE "OrderId" = $1 AND "Kind" = 1 AND "Status" = 2""",
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true)).ShouldBe(1);

            stack.Stripe.MarkPaid(checkout.OrderId, DateTimeOffset.UtcNow.AddMonths(1));
            await WaitPaidAfterVerificationNudgeAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
            stack.Stripe.CreateCount(checkout.OrderId).ShouldBe(1);
        }
        finally
        {
            stack.Stripe.ClearSeededSessions(checkout.OrderId);
        }
    }

    /// <summary>A matching session older than the ten-page chunk leaves a cursor and binds once after restart resumes the scan.</summary>
    /// <returns>The scan-continuation assertion task.</returns>
    [Fact]
    public async Task CheckoutRecoveryResumesBeyondTenPageScanBudgetAcrossRestart()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var stack = await keycloak.StackAsync(cancellationToken).ConfigureAwait(true);
        var token = (await keycloak.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true)).AccessToken;
        using var customer = new CommerceHttp(stack.CustomerGatewayAddress);
        var checkout = await CreateOrderAsync(customer, token, cancellationToken).ConfigureAwait(true);
        var connectionString = stack.Postgres.Orders.ConnectionString;
        var boundSession = await AwaitBoundProviderSessionAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        var subscriptionId = stack.Stripe.State(checkout.OrderId).SubscriptionId;

        // The matching session is older than twelve hundred newer provider
        // sessions, so the ten-page chunk stops before reaching it. A fixed
        // window six hours back keeps unrelated scenarios out of the page order.
        var targetCreated = DateTimeOffset.UtcNow.AddHours(-6);
        stack.Stripe.SetSessionCreated(checkout.OrderId, targetCreated);
        var noise = stack.Stripe.SeedSessionPageNoise(checkout.OrderId, 1200, targetCreated.AddSeconds(1));
        var now = DateTimeOffset.UtcNow;
        var window = (Start: now.AddHours(-26), End: targetCreated.AddMinutes(21));
        try
        {
            await ExpireCheckoutAndRequeueCreateAsync(stack, checkout.OrderId, cancellationToken, window).ConfigureAwait(true);
            await BoundedWait.UntilAsync(
                async probe => await Db.TextAsync(
                    connectionString,
                    """SELECT "CheckoutRecoveryCursor" FROM orders."Orders" WHERE "Id" = $1""",
                    probe,
                    checkout.OrderId).ConfigureAwait(true) is not null,
                TimeSpan.FromSeconds(120),
                "The first recovery chunk did not persist its resumable cursor.",
                cancellationToken).ConfigureAwait(true);

            // The chunk exhausted its ten pages without the matching session:
            // the last serviceable page leaves the older noise cursor, no
            // candidate and no bound checkout behind.
            var persistedCursor = await Db.TextAsync(
                connectionString,
                """SELECT "CheckoutRecoveryCursor" FROM orders."Orders" WHERE "Id" = $1""",
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true);
            persistedCursor.ShouldBe("window:" + noise[200]);
            (await Db.ScalarAsync(
                connectionString,
                """SELECT count(*) FROM orders."Orders" WHERE "Id" = $1 AND "CheckoutProviderSessionId" IS NULL""",
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true)).ShouldBe(1);
            (await Db.TextAsync(
                connectionString,
                """SELECT "CheckoutRecoverySessionId" FROM orders."Orders" WHERE "Id" = $1""",
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true)).ShouldBe(boundSession);
            (await Db.TextAsync(
                connectionString,
                """SELECT "CheckoutRecoverySubscriptionId" FROM orders."Orders" WHERE "Id" = $1""",
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true)).ShouldBe(subscriptionId);
            stack.Stripe.CreateCount(checkout.OrderId).ShouldBe(1);
            stack.Stripe.SessionCreateAttemptCount(checkout.OrderId).ShouldBe(1);

            // Completing the filtered list and hiding search leaves the
            // restarted fixed-window scan as the only path into the session.
            stack.Stripe.SetSubscriptionSearchHidden(checkout.OrderId);
            await stack.RestartOrdersAsync(cancellationToken).ConfigureAwait(true);
            _ = await ExecuteAsync(
                stack,
                """WITH due AS (UPDATE orders."ReconciliationJobs" SET "DueAt" = now(), "LeaseToken" = NULL, "LeaseUntil" = NULL WHERE "OrderId" = $1 AND "Kind" = 1 AND "Status" = 1 RETURNING 1) SELECT count(*) FROM due""",
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true);
            await BoundedWait.UntilAsync(
                async probe => string.Equals(
                    await Db.TextAsync(
                        connectionString,
                        """SELECT "CheckoutProviderSessionId" FROM orders."Orders" WHERE "Id" = $1""",
                        probe,
                        checkout.OrderId).ConfigureAwait(true),
                    boundSession,
                    StringComparison.Ordinal),
                TimeSpan.FromSeconds(120),
                "The restarted worker did not resume the scan and bind the original session.",
                cancellationToken).ConfigureAwait(true);

            // The restarted attempt requested the persisted cursor and reached
            // the session beyond the budget without another provider create.
            _ = persistedCursor.ShouldNotBeNull();
            stack.Stripe.SessionScanCursors()
                .Contains(persistedCursor["window:".Length..], StringComparer.Ordinal)
                .ShouldBeTrue();
            stack.Stripe.CreateCount(checkout.OrderId).ShouldBe(1);
            stack.Stripe.SessionCreateAttemptCount(checkout.OrderId).ShouldBe(1);
            (await Db.ScalarAsync(
                connectionString,
                """SELECT count(*) FROM orders."Orders" WHERE "Id" = $1 AND "CheckoutProviderSessionId" = $2""",
                cancellationToken,
                checkout.OrderId,
                boundSession).ConfigureAwait(true)).ShouldBe(1);
            (await Db.TextAsync(
                connectionString,
                """SELECT "CheckoutRecoveryCursor" FROM orders."Orders" WHERE "Id" = $1""",
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true)).ShouldBeNull();
            (await Db.TextAsync(
                connectionString,
                """SELECT "CheckoutRecoverySessionId" FROM orders."Orders" WHERE "Id" = $1""",
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true)).ShouldBeNull();
            (await Db.TextAsync(
                connectionString,
                """SELECT "CheckoutRecoverySubscriptionId" FROM orders."Orders" WHERE "Id" = $1""",
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true)).ShouldBeNull();
            (await Db.ScalarAsync(
                connectionString,
                """SELECT count(*) FROM orders."ReconciliationJobs" WHERE "OrderId" = $1 AND "Kind" = 1 AND "Status" = 2""",
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true)).ShouldBe(1);
        }
        finally
        {
            stack.Stripe.SetSubscriptionSearchHidden(checkout.OrderId, hidden: false);
            stack.Stripe.ClearSeededSessions(checkout.OrderId);
        }
    }

    /// <summary>A partial filtered session list never binds its visible session and becomes actionable once the list settles.</summary>
    /// <returns>The incomplete-filtered-list assertion task.</returns>
    [Fact]
    public async Task IncompleteFilteredSessionListKeepsRecoveryIncompleteAndActionable()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var stack = await keycloak.StackAsync(cancellationToken).ConfigureAwait(true);
        var token = (await keycloak.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true)).AccessToken;
        using var customer = new CommerceHttp(stack.CustomerGatewayAddress);
        var checkout = await CreateOrderAsync(customer, token, cancellationToken).ConfigureAwait(true);
        var connectionString = stack.Postgres.Orders.ConnectionString;
        var boundSession = await AwaitBoundProviderSessionAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        var subscriptionId = stack.Stripe.State(checkout.OrderId).SubscriptionId;

        // A fixed window owned only by this order keeps the verifying scan
        // independent of sessions left by other integration tests. The real
        // session is older than more filtered pages than one bounded claim
        // consumes, so the checkpoint must resume the provider pages rather
        // than a manually toggled partial flag.
        var windowStart = DateTimeOffset.UtcNow.AddDays(-10);
        stack.Stripe.SetSessionCreated(checkout.OrderId, windowStart.AddMinutes(5));
        _ = stack.Stripe.SeedSubscriptionSessionPageNoise(checkout.OrderId, 120, windowStart.AddMinutes(10));
        var recovery = new CheckoutRecoveryState(
            windowStart,
            windowStart.AddHours(2),
            Cursor: null,
            CandidateSessionId: null,
            CandidateSubscriptionId: null);

        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        var scope = stack.Orders.Application.Services.CreateAsyncScope();
        await using var scopeLifetime = scope.ConfigureAwait(true);
        var billing = scope.ServiceProvider.GetRequiredService<ICommerceBilling>();
        var facts = await new OrderWorkStore(dataSource).LoadAsync(
            keycloak.CustomerA.TenantId.ToString("D"),
            checkout.OrderId,
            cancellationToken).ConfigureAwait(true);
        _ = facts.ShouldNotBeNull();
        var billingOrder = ToBillingOrder(facts) with
        {
            CheckoutSessionId = null,
            ProviderSubscriptionId = subscriptionId,
            CheckoutRecovery = recovery,
        };

        try
        {
            var incomplete = await billing.RecoverAsync(billingOrder, cancellationToken).ConfigureAwait(true);
            incomplete.Status.ShouldBe(BillingCheckoutStatus.Unavailable);
            incomplete.FailureCode.ShouldBe(BillingFailureCodes.CheckoutRecoveryIncomplete);
            incomplete.ProviderSessionId.ShouldBeNull();
            _ = incomplete.Recovery.ShouldNotBeNull();
            incomplete.Recovery.Cursor.ShouldNotBeNull().ShouldStartWith("filtered:");
            incomplete.Recovery.CandidateSessionId.ShouldBeNull();
            incomplete.Recovery.CandidateSubscriptionId.ShouldBe(subscriptionId);

            // The same checkpoint resumes the actual provider page cursor and
            // completes without a manual state change.
            var filteredCursor = incomplete.Recovery.Cursor["filtered:".Length..];
            var recovered = await billing.RecoverAsync(
                billingOrder with { CheckoutRecovery = incomplete.Recovery },
                cancellationToken).ConfigureAwait(true);
            recovered.Status.ShouldBe(BillingCheckoutStatus.Created);
            recovered.ProviderSessionId.ShouldBe(boundSession);
            recovered.FailureCode.ShouldBeNull();
            stack.Stripe.FilteredSessionScanCursors().ShouldContain(filteredCursor, StringComparer.Ordinal);
            stack.Stripe.CreateCount(checkout.OrderId).ShouldBe(1);
            stack.Stripe.SessionCreateAttemptCount(checkout.OrderId).ShouldBe(1);
        }
        finally
        {
            stack.Stripe.ClearSeededSessions(checkout.OrderId);
        }
    }

    /// <summary>Search and filtered discovery both resume their real provider pages across worker restarts.</summary>
    /// <returns>The persisted discovery checkpoint assertion task.</returns>
    [Fact]
    public async Task SearchAndFilteredDiscoveryResumePersistedProviderPagesAcrossRestart()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var stack = await keycloak.StackAsync(cancellationToken).ConfigureAwait(true);
        var token = (await keycloak.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true)).AccessToken;
        using var customer = new CommerceHttp(stack.CustomerGatewayAddress);
        var checkout = await CreateOrderAsync(customer, token, cancellationToken).ConfigureAwait(true);
        var connectionString = stack.Postgres.Orders.ConnectionString;
        var boundSession = await AwaitBoundProviderSessionAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        var subscriptionId = stack.Stripe.State(checkout.OrderId).SubscriptionId;

        // The real subscription is behind more search pages than one bounded
        // claim consumes, and the real session is behind more filtered pages
        // than the remaining discovery budget. Both checkpoints must come from
        // provider page cursors derived from actual response data.
        var windowStart = DateTimeOffset.UtcNow.AddDays(-12);
        stack.Stripe.SetSessionCreated(checkout.OrderId, windowStart.AddMinutes(5));
        _ = stack.Stripe.SeedSubscriptionSearchNoise(checkout.OrderId, 120);
        _ = stack.Stripe.SeedSubscriptionSessionPageNoise(checkout.OrderId, 120, windowStart.AddMinutes(10));
        var window = (Start: windowStart.AddHours(-24), End: windowStart.AddHours(2));
        try
        {
            await ExpireCheckoutAndRequeueCreateAsync(stack, checkout.OrderId, cancellationToken, window).ConfigureAwait(true);
            var searchCursor = await WaitForRecoveryCursorAsync(
                stack,
                checkout.OrderId,
                "search:",
                "The search discovery did not persist a provider page cursor.",
                cancellationToken).ConfigureAwait(true);
            (await Db.TextAsync(
                connectionString,
                """SELECT "CheckoutRecoverySubscriptionId" FROM orders."Orders" WHERE "Id" = $1""",
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true)).ShouldBeNull();

            await stack.RestartOrdersAsync(cancellationToken).ConfigureAwait(true);
            _ = await NudgeCheckoutJobAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
            var filteredCursor = await WaitForRecoveryCursorAsync(
                stack,
                checkout.OrderId,
                "filtered:",
                "The filtered-session discovery did not persist a provider page cursor.",
                cancellationToken).ConfigureAwait(true);
            stack.Stripe.SubscriptionSearchPages().ShouldContain(searchCursor["search:".Length..], StringComparer.Ordinal);
            (await Db.TextAsync(
                connectionString,
                """SELECT "CheckoutRecoverySubscriptionId" FROM orders."Orders" WHERE "Id" = $1""",
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true)).ShouldBe(subscriptionId);

            await stack.RestartOrdersAsync(cancellationToken).ConfigureAwait(true);
            _ = await NudgeCheckoutJobAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
            await AssertCheckoutBoundAsync(stack, checkout.OrderId, boundSession, cancellationToken).ConfigureAwait(true);
            stack.Stripe.FilteredSessionScanCursors().ShouldContain(filteredCursor["filtered:".Length..], StringComparer.Ordinal);
            (await Db.TextAsync(
                connectionString,
                """SELECT "CheckoutRecoveryCursor" FROM orders."Orders" WHERE "Id" = $1""",
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true)).ShouldBeNull();
            stack.Stripe.CreateCount(checkout.OrderId).ShouldBe(1);
            stack.Stripe.SessionCreateAttemptCount(checkout.OrderId).ShouldBe(1);
        }
        finally
        {
            stack.Stripe.ClearSeededSessions(checkout.OrderId);
        }
    }

    /// <summary>A stalled provider page stays bounded and resumes from the persisted cursor once the provider advances.</summary>
    /// <returns>The stalled-cursor assertion task.</returns>
    [Fact]
    public async Task StalledSessionScanCursorReturnsBoundedIncompleteAndResumes()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var stack = await keycloak.StackAsync(cancellationToken).ConfigureAwait(true);
        var token = (await keycloak.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true)).AccessToken;
        using var customer = new CommerceHttp(stack.CustomerGatewayAddress);
        var checkout = await CreateOrderAsync(customer, token, cancellationToken).ConfigureAwait(true);
        var connectionString = stack.Postgres.Orders.ConnectionString;
        var boundSession = await AwaitBoundProviderSessionAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        stack.Stripe.SetSubscriptionSearchHidden(checkout.OrderId);

        // The candidate is newer than 150 noise sessions in a window owned only
        // by this order, so exactly one hundred entries fill the first page and
        // the noise session at position one hundred becomes the stall cursor.
        // The window uses its own past offset so sessions parked by the
        // filtered-list case never change this page boundary.
        var windowStart = DateTimeOffset.UtcNow.AddDays(-20);
        stack.Stripe.SetSessionCreated(checkout.OrderId, windowStart.AddMinutes(5));
        var noise = stack.Stripe.SeedSessionPageNoise(checkout.OrderId, 150, windowStart.AddSeconds(2));
        var cursorSessionId = noise[noise.Count - 99];
        stack.Stripe.StallSessionScanAfter(cursorSessionId);
        var recovery = new CheckoutRecoveryState(
            windowStart,
            windowStart.AddHours(2),
            Cursor: null,
            CandidateSessionId: null,
            CandidateSubscriptionId: null);

        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        var scope = stack.Orders.Application.Services.CreateAsyncScope();
        await using var scopeLifetime = scope.ConfigureAwait(true);
        var billing = scope.ServiceProvider.GetRequiredService<ICommerceBilling>();
        var facts = await new OrderWorkStore(dataSource).LoadAsync(
            keycloak.CustomerA.TenantId.ToString("D"),
            checkout.OrderId,
            cancellationToken).ConfigureAwait(true);
        _ = facts.ShouldNotBeNull();
        var billingOrder = ToBillingOrder(facts) with
        {
            CheckoutSessionId = null,
            ProviderSubscriptionId = null,
            CheckoutRecovery = recovery,
        };

        try
        {
            var stalled = await billing.RecoverAsync(billingOrder, cancellationToken).ConfigureAwait(true);
            stalled.Status.ShouldBe(BillingCheckoutStatus.Unavailable);
            stalled.FailureCode.ShouldBe(BillingFailureCodes.CheckoutRecoveryIncomplete);
            stalled.ProviderSessionId.ShouldBeNull();
            _ = stalled.Recovery.ShouldNotBeNull();
            stalled.Recovery.Cursor.ShouldBe("window:" + cursorSessionId);
            stalled.Recovery.CandidateSessionId.ShouldBe(boundSession);
            stack.Stripe.SessionScanStallCount(cursorSessionId).ShouldBe(1);

            // Releasing the stall makes the same cursor advance, and the
            // candidate persisted from the first page binds without a create.
            stack.Stripe.ClearSessionScanStall(cursorSessionId);
            var resumed = await billing.RecoverAsync(
                billingOrder with { CheckoutRecovery = stalled.Recovery },
                cancellationToken).ConfigureAwait(true);
            resumed.Status.ShouldBe(BillingCheckoutStatus.Created);
            resumed.ProviderSessionId.ShouldBe(boundSession);
            resumed.FailureCode.ShouldBeNull();
            stack.Stripe.SessionScanStallCount(cursorSessionId).ShouldBe(1);
            stack.Stripe.CreateCount(checkout.OrderId).ShouldBe(1);
            stack.Stripe.SessionCreateAttemptCount(checkout.OrderId).ShouldBe(1);
        }
        finally
        {
            stack.Stripe.ClearSessionScanStall(cursorSessionId);
            stack.Stripe.SetSubscriptionSearchHidden(checkout.OrderId, hidden: false);
            stack.Stripe.ClearSeededSessions(checkout.OrderId);
        }
    }

    /// <summary>A hidden provider session keeps the same intent actionable and is adopted once visible.</summary>
    /// <returns>The visibility recovery assertion task.</returns>
    [Fact]
    public async Task TemporarilyInvisibleProviderSessionIsAdoptedLaterWithoutSecondCreate()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var stack = await keycloak.StackAsync(cancellationToken).ConfigureAwait(true);
        var token = (await keycloak.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true)).AccessToken;
        using var customer = new CommerceHttp(stack.CustomerGatewayAddress);
        var checkout = await CreateOrderAsync(customer, token, cancellationToken).ConfigureAwait(true);
        var boundSession = await AwaitBoundProviderSessionAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);

        stack.Stripe.SetSubscriptionSearchHidden(checkout.OrderId);
        stack.Stripe.HideSession(checkout.OrderId);
        var now = DateTimeOffset.UtcNow;
        var closedWindow = (now.AddHours(-48), now.AddHours(-25));
        stack.Stripe.SetSessionCreated(checkout.OrderId, now.AddHours(-30));
        try
        {
            // The provider already created this session but currently hides it
            // from every list and get response. The persisted attempt window has
            // also elapsed; an empty page is still unknown visibility, not
            // conclusive absence, and recovery must keep the intent actionable.
            await ExpireCheckoutAndRequeueCreateAsync(
                stack,
                checkout.OrderId,
                cancellationToken,
                closedWindow).ConfigureAwait(true);
            await WaitForCheckoutJobAsync(
                stack,
                checkout.OrderId,
                (int)ReconciliationStatus.Pending,
                BillingFailureCodes.CheckoutRecoveryIncomplete,
                cancellationToken).ConfigureAwait(true);
            await AssertCheckoutUnboundWithoutSecondCreateAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
            await ReplayOrderIntentAsync(customer, token, checkout, expectUsableUrl: false, cancellationToken).ConfigureAwait(true);

            stack.Stripe.ShowSession(checkout.OrderId);
            _ = await NudgeCheckoutJobAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
            await AssertCheckoutBoundAsync(stack, checkout.OrderId, boundSession, cancellationToken).ConfigureAwait(true);
            await ReplayOrderIntentAsync(customer, token, checkout, expectUsableUrl: true, cancellationToken).ConfigureAwait(true);
            await AssertRecoveredCheckoutCompletesOnceAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        }
        finally
        {
            stack.Stripe.ShowSession(checkout.OrderId);
            stack.Stripe.SetSubscriptionSearchHidden(checkout.OrderId, hidden: false);
        }
    }

    /// <summary>A provider session created at another price is never bound and recovers after correction.</summary>
    /// <returns>The wrong-price recovery assertion task.</returns>
    [Fact]
    public async Task WrongPriceProviderSessionIsNotBoundAndRecoversAfterCorrection()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var stack = await keycloak.StackAsync(cancellationToken).ConfigureAwait(true);
        var token = (await keycloak.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true)).AccessToken;
        using var customer = new CommerceHttp(stack.CustomerGatewayAddress);
        var checkout = await CreateOrderAsync(customer, token, cancellationToken).ConfigureAwait(true);
        var boundSession = await AwaitBoundProviderSessionAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        var now = DateTimeOffset.UtcNow;
        var window = (Start: now.AddHours(-26), End: now.AddHours(1));

        stack.Stripe.SetSubscriptionSearchHidden(checkout.OrderId);
        stack.Stripe.SetSessionAmountMinor(checkout.OrderId, checkout.TotalMinor + 500);
        try
        {
            await ExpireCheckoutAndRequeueCreateAsync(
                stack,
                checkout.OrderId,
                cancellationToken,
                window).ConfigureAwait(true);
            await WaitForCheckoutJobAsync(
                stack,
                checkout.OrderId,
                (int)ReconciliationStatus.Pending,
                BillingFailureCodes.AmountMismatch,
                cancellationToken).ConfigureAwait(true);
            await AssertCheckoutUnboundWithoutSecondCreateAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
            await ReplayOrderIntentAsync(customer, token, checkout, expectUsableUrl: false, cancellationToken).ConfigureAwait(true);

            stack.Stripe.SetSessionAmountMinor(checkout.OrderId, checkout.TotalMinor);
            _ = await NudgeCheckoutJobAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
            await AssertCheckoutBoundAsync(stack, checkout.OrderId, boundSession, cancellationToken).ConfigureAwait(true);
            await ReplayOrderIntentAsync(customer, token, checkout, expectUsableUrl: true, cancellationToken).ConfigureAwait(true);
            await AssertRecoveredCheckoutCompletesOnceAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        }
        finally
        {
            stack.Stripe.SetSessionAmountMinor(checkout.OrderId, checkout.TotalMinor);
            stack.Stripe.SetSubscriptionSearchHidden(checkout.OrderId, hidden: false);
        }
    }

    /// <summary>A same-total session carrying another price id is not bound and recovers after correction.</summary>
    /// <returns>The price-identity recovery assertion task.</returns>
    [Fact]
    public async Task SameTotalDifferentPriceProviderSessionIsNotBoundAndRecoversAfterCorrection()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var stack = await keycloak.StackAsync(cancellationToken).ConfigureAwait(true);
        var token = (await keycloak.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true)).AccessToken;
        using var customer = new CommerceHttp(stack.CustomerGatewayAddress);
        var checkout = await CreateOrderAsync(customer, token, cancellationToken).ConfigureAwait(true);
        var boundSession = await AwaitBoundProviderSessionAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        var now = DateTimeOffset.UtcNow;
        var window = (Start: now.AddHours(-26), End: now.AddHours(1));

        stack.Stripe.SetSubscriptionSearchHidden(checkout.OrderId);
        stack.Stripe.SetSessionPriceId(checkout.OrderId, StripeProviderFixture.SameTotalAlternatePriceId);
        try
        {
            await ExpireCheckoutAndRequeueCreateAsync(
                stack,
                checkout.OrderId,
                cancellationToken,
                window).ConfigureAwait(true);
            await WaitForCheckoutJobAsync(
                stack,
                checkout.OrderId,
                (int)ReconciliationStatus.Pending,
                BillingFailureCodes.PriceMismatch,
                cancellationToken).ConfigureAwait(true);
            await AssertCheckoutUnboundWithoutSecondCreateAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
            await ReplayOrderIntentAsync(customer, token, checkout, expectUsableUrl: false, cancellationToken).ConfigureAwait(true);

            stack.Stripe.SetSessionPriceId(checkout.OrderId, StripeProviderFixture.SharedPriceId);
            _ = await NudgeCheckoutJobAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
            await AssertCheckoutBoundAsync(stack, checkout.OrderId, boundSession, cancellationToken).ConfigureAwait(true);
            await ReplayOrderIntentAsync(customer, token, checkout, expectUsableUrl: true, cancellationToken).ConfigureAwait(true);
            await AssertRecoveredCheckoutCompletesOnceAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        }
        finally
        {
            stack.Stripe.SetSessionPriceId(checkout.OrderId, StripeProviderFixture.SharedPriceId);
            stack.Stripe.SetSubscriptionSearchHidden(checkout.OrderId, hidden: false);
        }
    }

    /// <summary>A session outside the durable attempt window is not bound until it returns inside.</summary>
    /// <returns>The out-of-window recovery assertion task.</returns>
    [Fact]
    public async Task OutOfWindowProviderSessionIsNotBoundAndIsAdoptedInsideTheAttemptWindow()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var stack = await keycloak.StackAsync(cancellationToken).ConfigureAwait(true);
        var token = (await keycloak.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true)).AccessToken;
        using var customer = new CommerceHttp(stack.CustomerGatewayAddress);
        var checkout = await CreateOrderAsync(customer, token, cancellationToken).ConfigureAwait(true);
        var boundSession = await AwaitBoundProviderSessionAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        var now = DateTimeOffset.UtcNow;
        var window = (Start: now.AddHours(-26), End: now.AddHours(1));

        stack.Stripe.SetSubscriptionSearchHidden(checkout.OrderId);
        stack.Stripe.SetSessionCreated(checkout.OrderId, now.AddDays(-30));
        try
        {
            await ExpireCheckoutAndRequeueCreateAsync(
                stack,
                checkout.OrderId,
                cancellationToken,
                window).ConfigureAwait(true);
            await WaitForCheckoutJobAsync(
                stack,
                checkout.OrderId,
                (int)ReconciliationStatus.Pending,
                BillingFailureCodes.CheckoutRecoveryIncomplete,
                cancellationToken).ConfigureAwait(true);
            await AssertCheckoutUnboundWithoutSecondCreateAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
            await ReplayOrderIntentAsync(customer, token, checkout, expectUsableUrl: false, cancellationToken).ConfigureAwait(true);

            stack.Stripe.SetSessionCreated(checkout.OrderId, DateTimeOffset.UtcNow);
            _ = await NudgeCheckoutJobAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
            await AssertCheckoutBoundAsync(stack, checkout.OrderId, boundSession, cancellationToken).ConfigureAwait(true);
            await ReplayOrderIntentAsync(customer, token, checkout, expectUsableUrl: true, cancellationToken).ConfigureAwait(true);
            await AssertRecoveredCheckoutCompletesOnceAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        }
        finally
        {
            stack.Stripe.SetSubscriptionSearchHidden(checkout.OrderId, hidden: false);
        }
    }

    /// <summary>A stored provider session outside the durable attempt window is never refreshed as this binding.</summary>
    /// <returns>The known-id window assertion task.</returns>
    [Fact]
    public async Task KnownProviderSessionOutsideAttemptWindowIsNotRefreshed()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var stack = await keycloak.StackAsync(cancellationToken).ConfigureAwait(true);
        var token = (await keycloak.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true)).AccessToken;
        using var customer = new CommerceHttp(stack.CustomerGatewayAddress);
        var checkout = await CreateOrderAsync(customer, token, cancellationToken).ConfigureAwait(true);
        var boundSession = await AwaitBoundProviderSessionAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        stack.Stripe.SetSessionCreated(checkout.OrderId, DateTimeOffset.UtcNow.AddDays(-30));

        await using var dataSource = NpgsqlDataSource.Create(stack.Postgres.Orders.ConnectionString);
        var scope = stack.Orders.Application.Services.CreateAsyncScope();
        await using var scopeLifetime = scope.ConfigureAwait(true);
        var billing = scope.ServiceProvider.GetRequiredService<ICommerceBilling>();
        var facts = await new OrderWorkStore(dataSource).LoadAsync(
            keycloak.CustomerA.TenantId.ToString("D"),
            checkout.OrderId,
            cancellationToken).ConfigureAwait(true);
        _ = facts.ShouldNotBeNull();
        var billingOrder = ToBillingOrder(facts);
        _ = billingOrder.CheckoutRecovery.ShouldNotBeNull();

        var result = await billing.RecoverAsync(billingOrder, cancellationToken).ConfigureAwait(true);
        result.Status.ShouldBe(BillingCheckoutStatus.Unavailable);
        result.FailureCode.ShouldBe(BillingFailureCodes.BindingMismatch);
        result.ProviderSessionId.ShouldBe(boundSession);
        stack.Stripe.CreateCount(checkout.OrderId).ShouldBe(1);
        stack.Stripe.SessionCreateAttemptCount(checkout.OrderId).ShouldBe(1);
        (await Db.TextAsync(
            stack.Postgres.Orders.ConnectionString,
            """SELECT "CheckoutProviderSessionId" FROM orders."Orders" WHERE "Id" = $1""",
            cancellationToken,
            checkout.OrderId).ConfigureAwait(true)).ShouldBe(boundSession);
    }

    /// <summary>Cross-page conflicting evidence keeps the intent actionable and resumes without manual requeue.</summary>
    /// <returns>The conflict recovery assertion task.</returns>
    [Fact]
    public async Task ConflictingSessionsStayActionableAndResumeWithoutManualRequeue()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var stack = await keycloak.StackAsync(cancellationToken).ConfigureAwait(true);
        var token = (await keycloak.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true)).AccessToken;
        using var customer = new CommerceHttp(stack.CustomerGatewayAddress);
        var checkout = await CreateOrderAsync(customer, token, cancellationToken).ConfigureAwait(true);
        var connectionString = stack.Postgres.Orders.ConnectionString;
        var boundSession = await AwaitBoundProviderSessionAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        await using var auxiliary = await stack.StartAuxiliaryOrdersHostAsync(
            cancellationToken,
            providerScanSeconds: 1,
            providerRetrySeconds: 1).ConfigureAwait(true);

        // Page one carries the alias and most noise; page two carries the original
        // session. A retry that resumes after the alias must not skip it and bind
        // the later-page session while both still exist.
        var now = DateTimeOffset.UtcNow;
        var window = (Start: now.AddHours(-26), End: now.AddHours(1));
        stack.Stripe.SetSessionCreated(checkout.OrderId, now.AddMinutes(-30));
        stack.Stripe.SetSubscriptionSearchHidden(checkout.OrderId);
        _ = stack.Stripe.SeedSessionPageNoise(checkout.OrderId, 120, now.AddMinutes(-20));
        stack.Stripe.AddBoundSessionAlias(checkout.OrderId);
        try
        {
            await ExpireCheckoutAndRequeueCreateAsync(
                stack,
                checkout.OrderId,
                cancellationToken,
                window).ConfigureAwait(true);
            await WaitForCheckoutJobAsync(
                stack,
                checkout.OrderId,
                (int)ReconciliationStatus.Pending,
                BillingFailureCodes.CheckoutConflict,
                cancellationToken).ConfigureAwait(true);
            await AssertCheckoutUnboundWithoutSecondCreateAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
            await ReplayOrderIntentAsync(customer, token, checkout, expectUsableUrl: false, cancellationToken).ConfigureAwait(true);

            var attemptsBeforeRetry = await Db.ScalarAsync(
                connectionString,
                """SELECT "Attempts" FROM orders."ReconciliationJobs" WHERE "OrderId" = $1 AND "Kind" = 1""",
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true);
            await BoundedWait.UntilAsync(
                async probe => await Db.ScalarAsync(
                    connectionString,
                    """SELECT "Attempts" FROM orders."ReconciliationJobs" WHERE "OrderId" = $1 AND "Kind" = 1 AND "Status" = 1 AND "LastErrorCategory" = 'checkout_conflict'""",
                    probe,
                    checkout.OrderId).ConfigureAwait(true) > attemptsBeforeRetry,
                TimeSpan.FromSeconds(60),
                "The worker did not retry the cross-page conflict while both provider sessions remained.",
                cancellationToken).ConfigureAwait(true);
            await AssertCheckoutUnboundWithoutSecondCreateAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);

            // Remove the conflicting alias and noise, then let the worker retry on its own.
            // No manual requeue or nudge is allowed.
            stack.Stripe.ClearSeededSessions(checkout.OrderId);
            await AssertCheckoutBoundAsync(stack, checkout.OrderId, boundSession, cancellationToken).ConfigureAwait(true);
            await ReplayOrderIntentAsync(customer, token, checkout, expectUsableUrl: true, cancellationToken).ConfigureAwait(true);
            await AssertRecoveredCheckoutCompletesOnceAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        }
        finally
        {
            stack.Stripe.ShowSession(checkout.OrderId);
            stack.Stripe.ClearSeededSessions(checkout.OrderId);
            stack.Stripe.SetSubscriptionSearchHidden(checkout.OrderId, hidden: false);
        }
    }

    /// <summary>After the create ambiguity window the worker recovers by lookup and never creates again.</summary>
    /// <returns>The lookup-only recovery assertion task.</returns>
    [Fact]
    public async Task AmbiguousCheckoutRecoversBoundProviderSessionWithoutSecondCreate()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var stack = await keycloak.StackAsync(cancellationToken).ConfigureAwait(true);
        var token = (await keycloak.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true)).AccessToken;
        using var customer = new CommerceHttp(stack.CustomerGatewayAddress);
        var checkout = await CreateOrderAsync(customer, token, cancellationToken).ConfigureAwait(true);
        var connectionString = stack.Postgres.Orders.ConnectionString;
        var boundSession = await AwaitBoundProviderSessionAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        stack.Stripe.SetSubscriptionSearchHidden(checkout.OrderId);
        await ExpireCheckoutAndRequeueCreateAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);

        await BoundedWait.UntilAsync(
            async probe => string.Equals(
                await Db.TextAsync(
                    connectionString,
                    """SELECT "CheckoutProviderSessionId" FROM orders."Orders" WHERE "Id" = $1""",
                    probe,
                    checkout.OrderId).ConfigureAwait(true),
                boundSession,
                StringComparison.Ordinal),
            TimeSpan.FromSeconds(90),
            "The worker did not recover the bound provider session by metadata lookup.",
            cancellationToken).ConfigureAwait(true);
        await AssertRecoveredCheckoutCompletesOnceAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
    }

    /// <summary>A lookup checkpoint produced after worker create selection is persisted and resumes the lookup.</summary>
    /// <returns>The persisted create-selection checkpoint assertion task.</returns>
    [Fact]
    public async Task CreateSelectionLookupCheckpointPersistsAndResumesWithoutCreate()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var stack = await keycloak.StackAsync(cancellationToken).ConfigureAwait(true);
        var token = (await keycloak.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true)).AccessToken;
        using var customer = new CommerceHttp(stack.CustomerGatewayAddress);
        var checkout = await CreateOrderAsync(customer, token, cancellationToken).ConfigureAwait(true);
        var connectionString = stack.Postgres.Orders.ConnectionString;
        var boundSession = await AwaitBoundProviderSessionAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        var now = DateTimeOffset.UtcNow;

        // The worker still selects the create path (its own 24h window has not
        // elapsed), but the adapter's first-attempt deadline and safety margin
        // have. The only valid provider action is a lookup whose search chunk
        // cannot finish in one claim, producing a resumable checkpoint.
        var window = (Start: now.AddHours(-24).AddMinutes(-56), End: now.AddHours(1));
        _ = stack.Stripe.SeedSubscriptionSearchNoise(checkout.OrderId, 120);
        try
        {
            await ExpireCheckoutAndRequeueCreateAsync(stack, checkout.OrderId, cancellationToken, window)
                .ConfigureAwait(true);
            await BoundedWait.UntilAsync(
                async probe => await Db.TextAsync(
                    connectionString,
                    """SELECT "CheckoutRecoveryCursor" FROM orders."Orders" WHERE "Id" = $1""",
                    probe,
                    checkout.OrderId).ConfigureAwait(true) is { } cursor &&
                    cursor.StartsWith("search:", StringComparison.Ordinal),
                TimeSpan.FromSeconds(120),
                "The create-selection lookup did not persist its provider search checkpoint.",
                cancellationToken).ConfigureAwait(true);
            var persistedCursor = await Db.TextAsync(
                connectionString,
                """SELECT "CheckoutRecoveryCursor" FROM orders."Orders" WHERE "Id" = $1""",
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true);
            persistedCursor.ShouldNotBeNull().ShouldStartWith("search:");
            await WaitForCheckoutJobAsync(
                stack,
                checkout.OrderId,
                (int)ReconciliationStatus.Pending,
                BillingFailureCodes.CheckoutRecoveryIncomplete,
                cancellationToken).ConfigureAwait(true);

            (await Db.TextAsync(
                connectionString,
                """SELECT "CheckoutRecoverySessionId" FROM orders."Orders" WHERE "Id" = $1""",
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true)).ShouldBeNull();
            (await Db.TextAsync(
                connectionString,
                """SELECT "CheckoutRecoverySubscriptionId" FROM orders."Orders" WHERE "Id" = $1""",
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true)).ShouldBeNull();
            await AssertCheckoutUnboundWithoutSecondCreateAsync(stack, checkout.OrderId, cancellationToken)
                .ConfigureAwait(true);

            // The persisted provider cursor, not a fresh search, resumes the
            // lookup and binds the original session without a create send.
            var searchPagesBeforeResume = stack.Stripe.SubscriptionSearchPages().Count;
            _ = await NudgeCheckoutJobAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
            await AssertCheckoutBoundAsync(stack, checkout.OrderId, boundSession, cancellationToken).ConfigureAwait(true);
            stack.Stripe.SubscriptionSearchPages()
                .Skip(searchPagesBeforeResume)
                .ShouldContain(persistedCursor["search:".Length..], StringComparer.Ordinal);
            (await Db.TextAsync(
                connectionString,
                """SELECT "CheckoutRecoveryCursor" FROM orders."Orders" WHERE "Id" = $1""",
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true)).ShouldBeNull();
            (await Db.ScalarAsync(
                connectionString,
                """SELECT count(*) FROM orders."ReconciliationJobs" WHERE "OrderId" = $1 AND "Kind" = 1 AND "Status" = 2""",
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true)).ShouldBe(1);
        }
        finally
        {
            stack.Stripe.ClearSeededSessions(checkout.OrderId);
        }
    }

    /// <summary>An effective-account mismatch keeps lookup recovery retryable and resumes after account correction.</summary>
    /// <returns>The configuration-drift recovery assertion task.</returns>
    [Fact]
    public async Task EffectiveAccountMismatchKeepsLookupJobRetryableAndRecoversWithoutCreate()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var stack = await keycloak.StackAsync(cancellationToken).ConfigureAwait(true);
        var token = (await keycloak.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true)).AccessToken;
        using var customer = new CommerceHttp(stack.CustomerGatewayAddress);
        var checkout = await CreateOrderAsync(customer, token, cancellationToken).ConfigureAwait(true);
        var connectionString = stack.Postgres.Orders.ConnectionString;
        var boundSession = await AwaitBoundProviderSessionAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        var now = DateTimeOffset.UtcNow;
        var window = (Start: now.AddHours(-27), End: now.AddHours(1));

        stack.Stripe.SetEffectiveAccountId("acct_other_fixture");
        try
        {
            await ExpireCheckoutAndRequeueCreateAsync(stack, checkout.OrderId, cancellationToken, window)
                .ConfigureAwait(true);
            await WaitForCheckoutJobAsync(
                stack,
                checkout.OrderId,
                (int)ReconciliationStatus.Pending,
                BillingFailureCodes.ProviderAccountMismatch,
                cancellationToken).ConfigureAwait(true);
            await AssertCheckoutUnboundWithoutSecondCreateAsync(stack, checkout.OrderId, cancellationToken)
                .ConfigureAwait(true);

            // Configuration drift never abandons the job; correcting the account
            // lets the same lookup recover the already-created session.
            stack.Stripe.SetEffectiveAccountId(StripeProviderFixture.AccountId);
            _ = await NudgeCheckoutJobAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
            await AssertCheckoutBoundAsync(stack, checkout.OrderId, boundSession, cancellationToken).ConfigureAwait(true);
            (await Db.ScalarAsync(
                connectionString,
                """SELECT count(*) FROM orders."ReconciliationJobs" WHERE "OrderId" = $1 AND "Kind" = 1 AND "Status" = 2""",
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true)).ShouldBe(1);
        }
        finally
        {
            stack.Stripe.SetEffectiveAccountId(StripeProviderFixture.AccountId);
        }
    }

    /// <summary>A server subscription mismatch clears every recovery position so a fresh scan cannot trust stale evidence.</summary>
    /// <returns>The cleared-conflict assertion task.</returns>
    [Fact]
    public async Task AttemptWindowSubscriptionMismatchClearsRecoveryAndFreshScanAdoptsSession()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var stack = await keycloak.StackAsync(cancellationToken).ConfigureAwait(true);
        var token = (await keycloak.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true)).AccessToken;
        using var customer = new CommerceHttp(stack.CustomerGatewayAddress);
        var checkout = await CreateOrderAsync(customer, token, cancellationToken).ConfigureAwait(true);
        var connectionString = stack.Postgres.Orders.ConnectionString;
        var boundSession = await AwaitBoundProviderSessionAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);

        // The saved candidate subscription is stale. Resuming after the older
        // noise session completes the window scan without re-seeing the
        // candidate, so the branch compares a fresh provider read against the
        // saved subscription value.
        var windowStart = DateTimeOffset.UtcNow.AddDays(-5);
        stack.Stripe.SetSessionCreated(checkout.OrderId, windowStart.AddMinutes(5));
        var noise = stack.Stripe.SeedSessionPageNoise(checkout.OrderId, 1, windowStart.AddMinutes(1));
        stack.Stripe.MarkPaid(checkout.OrderId, DateTimeOffset.UtcNow.AddMonths(1));
        var recovery = new CheckoutRecoveryState(
            windowStart,
            windowStart.AddHours(2),
            Cursor: "window:" + noise[0],
            CandidateSessionId: boundSession,
            CandidateSubscriptionId: "sub_stale_fixture");

        try
        {
            await using var dataSource = NpgsqlDataSource.Create(connectionString);
            var scope = stack.Orders.Application.Services.CreateAsyncScope();
            await using var scopeLifetime = scope.ConfigureAwait(true);
            var billing = scope.ServiceProvider.GetRequiredService<ICommerceBilling>();
            var facts = await new OrderWorkStore(dataSource).LoadAsync(
                keycloak.CustomerA.TenantId.ToString("D"),
                checkout.OrderId,
                cancellationToken).ConfigureAwait(true);
            _ = facts.ShouldNotBeNull();
            var billingOrder = ToBillingOrder(facts) with
            {
                CheckoutSessionId = null,
                ProviderSubscriptionId = null,
                CheckoutRecovery = recovery,
            };

            var conflict = await billing.RecoverAsync(billingOrder, cancellationToken).ConfigureAwait(true);
            conflict.Status.ShouldBe(BillingCheckoutStatus.Unavailable);
            conflict.FailureCode.ShouldBe(BillingFailureCodes.CheckoutConflict);
            conflict.ProviderSessionId.ShouldBe(boundSession);
            _ = conflict.Recovery.ShouldNotBeNull();
            conflict.Recovery.Cursor.ShouldBeNull();
            conflict.Recovery.CandidateSessionId.ShouldBeNull();
            conflict.Recovery.CandidateSubscriptionId.ShouldBeNull();
            stack.Stripe.SessionCreateAttemptCount(checkout.OrderId).ShouldBe(1);

            // With corrected provider data, the cleared checkpoint forces fresh
            // discovery, which adopts the same session without a create.
            stack.Stripe.MarkUnpaid(checkout.OrderId);
            var recovered = await billing.RecoverAsync(
                billingOrder with { CheckoutRecovery = conflict.Recovery },
                cancellationToken).ConfigureAwait(true);
            recovered.Status.ShouldBe(BillingCheckoutStatus.Created);
            recovered.ProviderSessionId.ShouldBe(boundSession);
            recovered.FailureCode.ShouldBeNull();
            stack.Stripe.CreateCount(checkout.OrderId).ShouldBe(1);
            stack.Stripe.SessionCreateAttemptCount(checkout.OrderId).ShouldBe(1);
        }
        finally
        {
            stack.Stripe.MarkUnpaid(checkout.OrderId);
            stack.Stripe.ClearSeededSessions(checkout.OrderId);
        }
    }

    /// <summary>An explicit provider veto survives the claim so later claims only look the create up.</summary>
    /// <returns>The forbidden-replay assertion task.</returns>
    [Fact]
    public async Task ProviderNoRetryGuidanceForbidsCreateOnLaterClaims()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var stack = await keycloak.StackAsync(cancellationToken).ConfigureAwait(true);
        var token = (await keycloak.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true)).AccessToken;
        using var customer = new CommerceHttp(stack.CustomerGatewayAddress);
        var checkout = await CreateOrderAsync(customer, token, cancellationToken).ConfigureAwait(true);
        var connectionString = stack.Postgres.Orders.ConnectionString;
        var boundSession = await AwaitBoundProviderSessionAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);

        // The create is still inside its durable window: only the provider's
        // explicit veto forbids replaying it.
        stack.Stripe.FailNextSessionCreate(checkout.OrderId, statusCode: 503, shouldRetry: false);
        await ExpireCheckoutAndRequeueCreateInsideWindowAsync(stack, checkout.OrderId, cancellationToken)
            .ConfigureAwait(true);

        await BoundedWait.UntilAsync(
            async probe => await Db.ScalarAsync(
                connectionString,
                """SELECT count(*) FROM orders."Orders" WHERE "Id" = $1 AND "CheckoutCreateForbiddenAt" IS NOT NULL""",
                probe,
                checkout.OrderId).ConfigureAwait(true) == 1,
            TimeSpan.FromSeconds(90),
            "The provider create-replay veto was not recorded durably.",
            cancellationToken).ConfigureAwait(true);
        stack.Stripe.SessionCreateAttemptCount(checkout.OrderId).ShouldBe(2);
        stack.Stripe.CreateCount(checkout.OrderId).ShouldBe(1);

        // The next claim must recover by lookup only: the marker stays set and
        // the original session is rebound without another POST.
        _ = await NudgeCheckoutJobAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        var rebound = await AwaitBoundProviderSessionAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        rebound.ShouldBe(boundSession);
        (await Db.ScalarAsync(
            connectionString,
            """SELECT count(*) FROM orders."Orders" WHERE "Id" = $1 AND "CheckoutCreateForbiddenAt" IS NOT NULL""",
            cancellationToken,
            checkout.OrderId).ConfigureAwait(true)).ShouldBe(1);
        stack.Stripe.SessionCreateAttemptCount(checkout.OrderId).ShouldBe(2);
    }

    /// <summary>A create that outlives its lease forces the next claim to resolve the send by lookup only.</summary>
    /// <returns>The expired-lease assertion task.</returns>
    [Fact]
    public async Task ExpiredCheckoutLeaseForcesLookupOnlyWithoutAnotherCreate()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var stack = await keycloak.StackAsync(cancellationToken).ConfigureAwait(true);
        var token = (await keycloak.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true)).AccessToken;
        using var customer = new CommerceHttp(stack.CustomerGatewayAddress);
        var checkout = await CreateOrderAsync(customer, token, cancellationToken).ConfigureAwait(true);
        var connectionString = stack.Postgres.Orders.ConnectionString;
        var boundSession = await AwaitBoundProviderSessionAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);

        // An uncleared checkout lease past its expiry is durable evidence that a
        // provider create may have escaped without its outcome being recorded.
        // Only lookup may resolve it; the create window is still open otherwise.
        _ = await ExecuteAsync(
            stack,
            string.Join(
                '\n',
                "WITH reset AS (",
                "    UPDATE orders.\"Orders\"",
                "    SET \"CheckoutProviderSessionId\" = NULL,",
                "        \"CheckoutUrl\" = NULL,",
                "        \"CheckoutExpiresAt\" = NULL,",
                "        \"CheckoutSessionBoundAt\" = NULL,",
                "        \"CheckoutRecoveryWindowStart\" = NULL,",
                "        \"CheckoutRecoveryWindowEnd\" = NULL,",
                "        \"CheckoutRecoveryCursor\" = NULL,",
                "        \"CheckoutRecoverySessionId\" = NULL,",
                "        \"CheckoutRecoverySubscriptionId\" = NULL,",
                "        \"CheckoutCreateAttempts\" = 1,",
                "        \"CheckoutRequestedAt\" = now() - interval '2 hours',",
                "        \"LastCheckoutAttemptAt\" = now() - interval '1 minute',",
                "        \"CheckoutCreateDeadline\" = now() + interval '23 hours',",
                "        \"CheckoutLookupOnlyAt\" = NULL,",
                "        \"CheckoutCreateForbiddenAt\" = NULL,",
                "        \"CheckoutLeaseToken\" = '00000000-0000-0000-0000-000000000001'::uuid,",
                "        \"CheckoutLeaseUntil\" = now() - interval '1 minute'",
                "    WHERE \"Id\" = $1",
                "    RETURNING 1",
                ")",
                "SELECT count(*) FROM reset"),
            cancellationToken,
            checkout.OrderId).ConfigureAwait(true);
        _ = await RequeueCheckoutJobAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);

        await BoundedWait.UntilAsync(
            async probe => await Db.ScalarAsync(
                connectionString,
                """SELECT count(*) FROM orders."Orders" WHERE "Id" = $1 AND "CheckoutLookupOnlyAt" IS NOT NULL""",
                probe,
                checkout.OrderId).ConfigureAwait(true) == 1,
            TimeSpan.FromSeconds(90),
            "The expired checkout lease did not force lookup-only recovery.",
            cancellationToken).ConfigureAwait(true);
        await AssertCheckoutBoundAsync(stack, checkout.OrderId, boundSession, cancellationToken).ConfigureAwait(true);
        stack.Stripe.SessionCreateAttemptCount(checkout.OrderId).ShouldBe(1);
        stack.Stripe.CreateCount(checkout.OrderId).ShouldBe(1);
        (await Db.ScalarAsync(
            connectionString,
            """SELECT count(*) FROM orders."Orders" WHERE "Id" = $1 AND "CheckoutCreateForbiddenAt" IS NOT NULL""",
            cancellationToken,
            checkout.OrderId).ConfigureAwait(true)).ShouldBe(0);
    }

    /// <summary>A create cutoff persisted under a shorter setting survives a restart with a longer one.</summary>
    /// <returns>The persisted-cutoff assertion task.</returns>
    [Fact]
    public async Task PersistedCreateDeadlineBlocksLongerAmbiguitySetting()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var stack = await keycloak.StackAsync(cancellationToken).ConfigureAwait(true);
        var token = (await keycloak.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true)).AccessToken;
        using var customer = new CommerceHttp(stack.CustomerGatewayAddress);
        var checkout = await CreateOrderAsync(customer, token, cancellationToken).ConfigureAwait(true);
        var connectionString = stack.Postgres.Orders.ConnectionString;
        var boundSession = await AwaitBoundProviderSessionAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        _ = (await Db.TimestampAsync(
            connectionString,
            """SELECT "CheckoutCreateDeadline" FROM orders."Orders" WHERE "Id" = $1""",
            cancellationToken,
            checkout.OrderId).ConfigureAwait(true)).ShouldNotBeNull();

        // Model a cutoff fixed by a previous shorter setting. The live host runs
        // the default 24h window, which must not recompute and reopen it.
        _ = await ExecuteAsync(
            stack,
            string.Join(
                '\n',
                "WITH reset AS (",
                "    UPDATE orders.\"Orders\"",
                "    SET \"CheckoutProviderSessionId\" = NULL,",
                "        \"CheckoutUrl\" = NULL,",
                "        \"CheckoutExpiresAt\" = NULL,",
                "        \"CheckoutSessionBoundAt\" = NULL,",
                "        \"CheckoutRecoveryWindowStart\" = NULL,",
                "        \"CheckoutRecoveryWindowEnd\" = NULL,",
                "        \"CheckoutRecoveryCursor\" = NULL,",
                "        \"CheckoutRecoverySessionId\" = NULL,",
                "        \"CheckoutRecoverySubscriptionId\" = NULL,",
                "        \"CheckoutCreateAttempts\" = 1,",
                "        \"CheckoutRequestedAt\" = now() - interval '2 hours',",
                "        \"LastCheckoutAttemptAt\" = now() - interval '2 hours',",
                "        \"CheckoutCreateDeadline\" = now() - interval '1 minute',",
                "        \"CheckoutLookupOnlyAt\" = NULL,",
                "        \"CheckoutCreateForbiddenAt\" = NULL,",
                "        \"CheckoutLeaseToken\" = NULL,",
                "        \"CheckoutLeaseUntil\" = NULL",
                "    WHERE \"Id\" = $1",
                "    RETURNING 1",
                ")",
                "SELECT count(*) FROM reset"),
            cancellationToken,
            checkout.OrderId).ConfigureAwait(true);
        _ = await RequeueCheckoutJobAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);

        await BoundedWait.UntilAsync(
            async probe => await Db.ScalarAsync(
                connectionString,
                """SELECT count(*) FROM orders."Orders" WHERE "Id" = $1 AND "CheckoutLookupOnlyAt" IS NOT NULL""",
                probe,
                checkout.OrderId).ConfigureAwait(true) == 1,
            TimeSpan.FromSeconds(90),
            "The persisted create cutoff did not force lookup-only recovery.",
            cancellationToken).ConfigureAwait(true);
        await AssertCheckoutBoundAsync(stack, checkout.OrderId, boundSession, cancellationToken).ConfigureAwait(true);
        stack.Stripe.SessionCreateAttemptCount(checkout.OrderId).ShouldBe(1);
        stack.Stripe.CreateCount(checkout.OrderId).ShouldBe(1);
    }

    /// <summary>A cancellation before the create POST releases the expired lease so a later claim can create.</summary>
    /// <returns>The pre-dispatch assertion task.</returns>
    [Fact]
    public async Task PreDispatchLeaseExpiryReleasesUndispatchedCheckout()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var stack = await keycloak.StackAsync(cancellationToken).ConfigureAwait(true);
        var token = (await keycloak.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true)).AccessToken;
        using var customer = new CommerceHttp(stack.CustomerGatewayAddress);
        var checkout = await CreateOrderAsync(customer, token, cancellationToken).ConfigureAwait(true);
        var connectionString = stack.Postgres.Orders.ConnectionString;
        var boundSession = await AwaitBoundProviderSessionAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        await WaitForInitialVerificationToResettleAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        stack.Stripe.SessionCreateAttemptCount(checkout.OrderId).ShouldBe(1);

        try
        {
            await stack.RestartOrdersWithProviderWorkAsync(
                leaseSeconds: 5,
                ambiguityHours: 24,
                cancellationToken).ConfigureAwait(true);
            await ResetToInnerWindowCreateAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);

            // The price verification account read passes; the create-verification
            // account read blocks until the five-second claim lease cancels it.
            // No checkout POST can be dispatched by the canceled attempt.
            stack.Stripe.PauseAccountReadAfter(skipCount: 1);
            _ = await RequeueCheckoutJobAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
            await stack.Stripe.WaitForAccountPauseCanceledAsync(cancellationToken).ConfigureAwait(true);

            // Observe the counter at the abort instant: the worker is still
            // recording the failure under the current claim, so no later claim
            // can have dispatched its own create yet. A POST here would prove
            // the canceled attempt escaped before dispatch was supposed to occur.
            stack.Stripe.SessionCreateAttemptCount(checkout.OrderId).ShouldBe(1);

            await BoundedWait.UntilAsync(
                async probe => await Db.ScalarAsync(
                    connectionString,
                    """SELECT count(*) FROM orders."Orders" WHERE "Id" = $1 AND "CheckoutLeaseToken" IS NULL""",
                    probe,
                    checkout.OrderId).ConfigureAwait(true) == 1,
                TimeSpan.FromSeconds(30),
                "The pre-dispatch cancellation did not release the expired checkout lease.",
                cancellationToken).ConfigureAwait(true);
            (await Db.ScalarAsync(
                connectionString,
                """SELECT count(*) FROM orders."Orders" WHERE "Id" = $1 AND "CheckoutLookupOnlyAt" IS NULL""",
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true)).ShouldBe(1);

            // No lookup-only marker means the released checkout may create on a
            // later claim; the replayed POST adopts the existing session.
            await BoundedWait.UntilAsync(
                _ => Task.FromResult(stack.Stripe.SessionCreateAttemptCount(checkout.OrderId) == 2),
                TimeSpan.FromSeconds(90),
                "The released checkout did not create on a later claim.",
                cancellationToken).ConfigureAwait(true);
            _ = await AwaitBoundProviderSessionAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
            stack.Stripe.CreateCount(checkout.OrderId).ShouldBe(1);
            stack.Stripe.SessionCreateAttemptCount(checkout.OrderId).ShouldBe(2);
            (await Db.ScalarAsync(
                connectionString,
                """SELECT count(*) FROM orders."Orders" WHERE "Id" = $1 AND "CheckoutLookupOnlyAt" IS NULL""",
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true)).ShouldBe(1);
            (await Db.TextAsync(
                connectionString,
                """SELECT "CheckoutProviderSessionId" FROM orders."Orders" WHERE "Id" = $1""",
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true)).ShouldBe(boundSession);
        }
        finally
        {
            stack.Stripe.ResetPauses();
            await stack.RestartOrdersWithStandardWorkAsync(CancellationToken.None).ConfigureAwait(true);
        }
    }

    /// <summary>A stale undispatched cleanup never faults or overwrites the successor's checkout lease.</summary>
    /// <returns>The database-fence assertion task.</returns>
    [Fact]
    public async Task StaleUndispatchedReleaseCannotOverwriteSuccessorCheckoutLease()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var stack = await keycloak.StackAsync(cancellationToken).ConfigureAwait(true);
        var token = (await keycloak.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true)).AccessToken;
        using var customer = new CommerceHttp(stack.CustomerGatewayAddress);
        var checkout = await CreateOrderAsync(customer, token, cancellationToken).ConfigureAwait(true);
        var connectionString = stack.Postgres.Orders.ConnectionString;
        _ = await AwaitBoundProviderSessionAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        await WaitForInitialVerificationToResettleAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);

        var tenantId = keycloak.CustomerA.TenantId.ToString("D");

        // A stale attempt owns the order's checkout lease before its claim ends.
        var staleToken = Guid.NewGuid();
        var scope = stack.Orders.Application.Services.CreateAsyncScope();
        await using (scope.ConfigureAwait(true))
        {
            scope.ServiceProvider.GetRequiredService<OperationContext>().Initialize(DataScope.ForTenant(tenantId));
            var orders = scope.ServiceProvider.GetRequiredService<IGenericWriteRepository<Order, Guid>>();
            var unitOfWork = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
            var order = await orders.LoadForUpdateAsync(checkout.OrderId, cancellationToken).ConfigureAwait(true);
            _ = order.ShouldNotBeNull();
            var now = DateTimeOffset.UtcNow;
            order.TryBeginCheckoutLease(staleToken, now.AddMinutes(5), now).ShouldBeTrue();
            _ = await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(true);
        }

        // The attempt's job lease has expired, so the known no-dispatch outcome
        // arrives through the real handler instead of the live worker.
        var jobId = Guid.Parse((await Db.TextAsync(
            connectionString,
            """SELECT "Id"::text FROM orders."ReconciliationJobs" WHERE "OrderId" = $1 AND "Kind" = 1 AND "IsDeleted" = FALSE""",
            cancellationToken,
            checkout.OrderId).ConfigureAwait(true))!);
        (await ExecuteAsync(
            stack,
            """WITH expired AS (UPDATE orders."ReconciliationJobs" SET "LeaseToken" = $2, "LeaseUntil" = now() - interval '1 minute' WHERE "Id" = $1 RETURNING 1) SELECT count(*) FROM expired""",
            cancellationToken,
            jobId,
            staleToken).ConfigureAwait(true)).ShouldBe(1);

        // Hold the order row while the handler loads the stale token; its own
        // fenced UPDATE then races the successor's commit instead of observing
        // the released version.
        var successorToken = Guid.NewGuid();
        var locker = new NpgsqlConnection(connectionString);
        await using var lockerLifetime = locker.ConfigureAwait(true);
        await locker.OpenAsync(cancellationToken).ConfigureAwait(true);
        var lockerTransaction = await locker.BeginTransactionAsync(cancellationToken).ConfigureAwait(true);
        await using var lockerTransactionLifetime = lockerTransaction.ConfigureAwait(true);
        var lockerCommand = new NpgsqlCommand(
            """SELECT 1 FROM orders."Orders" WHERE "Id" = $1 FOR UPDATE""",
            locker,
            lockerTransaction);
        await using var lockerCommandLifetime = lockerCommand.ConfigureAwait(true);
        _ = lockerCommand.Parameters.AddWithValue(checkout.OrderId);
        _ = await lockerCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(true);

        var recorded = ProviderReconciliationLeaseTestHelpers.InvokeOrdersAsync(
            stack,
            tenantId,
            new RecordReconciliationFailureCommand(
                tenantId,
                checkout.OrderId,
                jobId,
                staleToken,
                BillingFailureCodes.CreateNotDispatched,
                DateTimeOffset.UtcNow.AddMinutes(1),
                Abandon: false)
            {
                Undispatched = true,
            },
            cancellationToken);

        await WaitForBlockedOrdersUpdateAsync(stack, cancellationToken).ConfigureAwait(true);

        // The successor takes the lease; the handler's already-dispatched
        // UPDATE still carries the old token and must affect no rows.
        lockerCommand.CommandText =
            """UPDATE orders."Orders" SET "CheckoutLeaseToken" = $2, "CheckoutLeaseUntil" = now() + interval '5 minutes' WHERE "Id" = $1""";
        lockerCommand.Parameters.Clear();
        _ = lockerCommand.Parameters.AddWithValue(checkout.OrderId);
        _ = lockerCommand.Parameters.AddWithValue(successorToken);
        (await lockerCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(true)).ShouldBe(1);
        await lockerTransaction.CommitAsync(cancellationToken).ConfigureAwait(true);

        // A conflict reset makes the host's trailing transactional save a true
        // no-op; without it the replayed stale UPDATE faults the command.
        var drained = await recorded.ConfigureAwait(true);
        drained.IsError.ShouldBeFalse();
        drained.Value.ShouldBeFalse();
        (await Db.TextAsync(
            connectionString,
            """SELECT "CheckoutLeaseToken"::text FROM orders."Orders" WHERE "Id" = $1""",
            cancellationToken,
            checkout.OrderId).ConfigureAwait(true)).ShouldBe(successorToken.ToString("D"));
    }

    private static Task WaitForBlockedOrdersUpdateAsync(CommerceStack stack, CancellationToken cancellationToken) =>
        BoundedWait.UntilAsync(
            async probe => await Db.ScalarAsync(
                stack.Postgres.Orders.ConnectionString,
                """SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND pid <> pg_backend_pid() AND state = 'active' AND wait_event_type = 'Lock' AND query LIKE '%UPDATE orders."Orders"%'""",
                probe).ConfigureAwait(true) >= 1,
            TimeSpan.FromSeconds(15),
            "The stale undispatched cleanup never attempted its fenced order update.",
            cancellationToken);

    /// <summary>A known no-dispatch outcome persists through graceful shutdown and creates again after restart.</summary>
    /// <returns>The shutdown-cleanup assertion task.</returns>
    [Fact]
    public async Task GracefulShutdownPersistsUndispatchedCheckoutRelease()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var stack = await keycloak.StackAsync(cancellationToken).ConfigureAwait(true);
        var token = (await keycloak.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true)).AccessToken;
        using var customer = new CommerceHttp(stack.CustomerGatewayAddress);
        var checkout = await CreateOrderAsync(customer, token, cancellationToken).ConfigureAwait(true);
        var connectionString = stack.Postgres.Orders.ConnectionString;
        var boundSession = await AwaitBoundProviderSessionAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);

        try
        {
            // A long claim lease makes the interruption unambiguous: host
            // shutdown, not lease expiry, cancels the create verification.
            await stack.RestartOrdersWithProviderWorkAsync(
                leaseSeconds: 60,
                ambiguityHours: 24,
                cancellationToken).ConfigureAwait(true);
            await WaitForInitialVerificationToResettleAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
            await ResetToInnerWindowCreateAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);

            // The price-verification account read passes; the create-
            // verification read blocks until host shutdown cancels it.
            stack.Stripe.PauseAccountReadAfter(skipCount: 1);
            _ = await RequeueCheckoutJobAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);

            // Shut down only after the create verification is confirmed blocked
            // inside its account read, so shutdown cancels preflight instead of
            // racing an attempt that never started.
            await stack.Stripe.WaitForAccountPauseEnteredAsync(cancellationToken).ConfigureAwait(true);
            await BoundedWait.UntilAsync(
                async probe => await Db.ScalarAsync(
                    connectionString,
                    """SELECT count(*) FROM orders."Orders" WHERE "Id" = $1 AND "CheckoutLeaseToken" IS NOT NULL""",
                    probe,
                    checkout.OrderId).ConfigureAwait(true) == 1,
                TimeSpan.FromSeconds(30),
                "The create attempt did not record its checkout lease before shutdown.",
                cancellationToken).ConfigureAwait(true);

            await stack.StopOrdersAsync(cancellationToken).ConfigureAwait(true);
            await BoundedWait.UntilAsync(
                async probe => await Db.ScalarAsync(
                    connectionString,
                    """SELECT count(*) FROM orders."Orders" WHERE "Id" = $1 AND "CheckoutLeaseToken" IS NULL""",
                    probe,
                    checkout.OrderId).ConfigureAwait(true) == 1,
                TimeSpan.FromSeconds(30),
                "The known no-dispatch outcome was not persisted through shutdown.",
                cancellationToken).ConfigureAwait(true);
            (await Db.ScalarAsync(
                connectionString,
                """SELECT count(*) FROM orders."Orders" WHERE "Id" = $1 AND "CheckoutLookupOnlyAt" IS NULL""",
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true)).ShouldBe(1);

            // The released lease is not ambiguous evidence: a later claim may
            // create again and adopts the original session by idempotency key.
            await stack.StartOrdersAsync(CancellationToken.None).ConfigureAwait(true);
            _ = await NudgeCheckoutJobAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
            await BoundedWait.UntilAsync(
                _ => Task.FromResult(stack.Stripe.SessionCreateAttemptCount(checkout.OrderId) == 2),
                TimeSpan.FromSeconds(90),
                "The released checkout did not create on the claim after restart.",
                cancellationToken).ConfigureAwait(true);
            _ = await AwaitBoundProviderSessionAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
            stack.Stripe.CreateCount(checkout.OrderId).ShouldBe(1);
            (await Db.TextAsync(
                connectionString,
                """SELECT "CheckoutProviderSessionId" FROM orders."Orders" WHERE "Id" = $1""",
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true)).ShouldBe(boundSession);
        }
        finally
        {
            stack.Stripe.ResetPauses();
            await stack.RestartOrdersWithStandardWorkAsync(CancellationToken.None).ConfigureAwait(true);
        }
    }

    /// <summary>A create whose response outlives its lease can only be resolved by lookup.</summary>
    /// <returns>The uncertain-dispatch assertion task.</returns>
    [Fact]
    public async Task UncertainDispatchLeaseExpiryForcesLookupOnly()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var stack = await keycloak.StackAsync(cancellationToken).ConfigureAwait(true);
        var token = (await keycloak.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true)).AccessToken;
        using var customer = new CommerceHttp(stack.CustomerGatewayAddress);
        var checkout = await CreateOrderAsync(customer, token, cancellationToken).ConfigureAwait(true);
        var connectionString = stack.Postgres.Orders.ConnectionString;
        var boundSession = await AwaitBoundProviderSessionAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        await WaitForInitialVerificationToResettleAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        stack.Stripe.SessionCreateAttemptCount(checkout.OrderId).ShouldBe(1);

        try
        {
            await stack.RestartOrdersWithProviderWorkAsync(
                leaseSeconds: 5,
                ambiguityHours: 24,
                cancellationToken).ConfigureAwait(true);
            await ResetToInnerWindowCreateAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);

            // The provider creates the session and then blocks its response
            // until the claim lease cancels the in-flight POST. The send may
            // have escaped, so the next claim may only look it up.
            stack.Stripe.PauseNextSessionCreateResponse();
            _ = await RequeueCheckoutJobAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
            await stack.Stripe.WaitForSessionCreatePauseCanceledAsync(cancellationToken).ConfigureAwait(true);

            await BoundedWait.UntilAsync(
                async probe => await Db.ScalarAsync(
                    connectionString,
                    """SELECT count(*) FROM orders."Orders" WHERE "Id" = $1 AND "CheckoutLookupOnlyAt" IS NOT NULL""",
                    probe,
                    checkout.OrderId).ConfigureAwait(true) == 1,
                TimeSpan.FromSeconds(90),
                "The uncertain create did not force lookup-only recovery.",
                cancellationToken).ConfigureAwait(true);
            _ = await AwaitBoundProviderSessionAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
            stack.Stripe.SessionCreateAttemptCount(checkout.OrderId).ShouldBe(2);
            stack.Stripe.CreateCount(checkout.OrderId).ShouldBe(1);

            await BoundedWait.UntilAsync(
                async probe => await Db.ScalarAsync(
                    connectionString,
                    """SELECT count(*) FROM orders."ReconciliationJobs" WHERE "OrderId" = $1 AND "Kind" = 1 AND "Status" = 2""",
                    probe,
                    checkout.OrderId).ConfigureAwait(true) == 1,
                TimeSpan.FromSeconds(30),
                "The lookup-only recovery did not complete the checkout job.",
                cancellationToken).ConfigureAwait(true);
            stack.Stripe.SessionCreateAttemptCount(checkout.OrderId).ShouldBe(2);
            (await Db.TextAsync(
                connectionString,
                """SELECT "CheckoutProviderSessionId" FROM orders."Orders" WHERE "Id" = $1""",
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true)).ShouldBe(boundSession);
        }
        finally
        {
            stack.Stripe.ResetPauses();
            await stack.RestartOrdersWithStandardWorkAsync(CancellationToken.None).ConfigureAwait(true);
        }
    }

    /// <summary>An evidence-free predecessor attempt upgrades to lookup-only and an expired cutoff without another create.</summary>
    /// <returns>The migration-backfill assertion task.</returns>
    [Fact]
    public async Task PredecessorSchemaBackfillPreservesLookupOnlyRecovery()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var stack = await CommerceStack.StartAsync(keycloak, cancellationToken).ConfigureAwait(true);
        var token = (await keycloak.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true)).AccessToken;
        using var customer = new CommerceHttp(stack.CustomerGatewayAddress);
        var checkout = await CreateOrderAsync(customer, token, cancellationToken).ConfigureAwait(true);
        var connectionString = stack.Postgres.Orders.ConnectionString;
        var boundSession = await AwaitBoundProviderSessionAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        await WaitForInitialVerificationToResettleAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);

        await stack.StopOrdersAsync(cancellationToken).ConfigureAwait(true);
        await SeedPredecessorAsync().ConfigureAwait(true);
        await MigrateAndStartOrdersAsync(stack, cancellationToken).ConfigureAwait(true);

        async Task SeedPredecessorAsync()
        {
            // Model an evidence-free two-hour-old predecessor attempt: the new
            // columns never existed, the binding and lease are gone, and no
            // cursor, candidate or ambiguity error proves what the create did.
            _ = await ExecuteAsync(
                stack,
                string.Join(
                    '\n',
                    "WITH reset AS (",
                    "    UPDATE orders.\"Orders\"",
                    "    SET \"CheckoutProviderSessionId\" = NULL,",
                    "        \"CheckoutUrl\" = NULL,",
                    "        \"CheckoutExpiresAt\" = NULL,",
                    "        \"CheckoutSessionBoundAt\" = NULL,",
                    "        \"CheckoutLeaseToken\" = NULL,",
                    "        \"CheckoutLeaseUntil\" = NULL,",
                    "        \"CheckoutCreateForbiddenAt\" = NULL,",
                    "        \"CheckoutCreateAttempts\" = 1,",
                    "        \"CheckoutRecoveryWindowStart\" = NULL,",
                    "        \"CheckoutRecoveryWindowEnd\" = NULL,",
                    "        \"CheckoutRecoveryCursor\" = NULL,",
                    "        \"CheckoutRecoverySessionId\" = NULL,",
                    "        \"CheckoutRecoverySubscriptionId\" = NULL,",
                    "        \"CheckoutLastErrorCategory\" = NULL,",
                    "        \"CheckoutRequestedAt\" = date_trunc('second', now()) - interval '3 hours',",
                    "        \"LastCheckoutAttemptAt\" = date_trunc('second', now()) - interval '2 hours'",
                    "    WHERE \"Id\" = $1",
                    "    RETURNING 1",
                    ")",
                    "SELECT count(*) FROM reset"),
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true);

            _ = await Db.ExecuteAsync(
                connectionString,
                """ALTER TABLE orders."Orders" DROP COLUMN IF EXISTS "CheckoutCreateDeadline";""",
                cancellationToken).ConfigureAwait(true);
            _ = await Db.ExecuteAsync(
                connectionString,
                """ALTER TABLE orders."Orders" DROP COLUMN IF EXISTS "CheckoutLookupOnlyAt";""",
                cancellationToken).ConfigureAwait(true);
            (await ExecuteAsync(
                stack,
                """WITH removed AS (DELETE FROM "__EFMigrationsHistory" WHERE "MigrationId" = $1 RETURNING 1) SELECT count(*) FROM removed""",
                cancellationToken,
                "20261209010000_AddCheckoutCreateDeadlineAndLookupOnly").ConfigureAwait(true)).ShouldBe(1);

            // Keep the job outside the worker's claim window so the migrated
            // state can be asserted before any recovery attempt starts.
            _ = await ExecuteAsync(
                stack,
                string.Join(
                    '\n',
                    "WITH requeued AS (",
                    "    UPDATE orders.\"ReconciliationJobs\"",
                    "    SET \"Status\" = 1,",
                    "        \"DueAt\" = now() + interval '1 hour',",
                    "        \"LeaseToken\" = NULL,",
                    "        \"LeaseUntil\" = NULL,",
                    "        \"CompletedAt\" = NULL",
                    "    WHERE \"OrderId\" = $1 AND \"Kind\" = 1 AND \"IsDeleted\" = FALSE",
                    "    RETURNING 1",
                    ")",
                    "SELECT count(*) FROM requeued"),
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true);
        }

        // Fail closed: every unbound predecessor attempt is lookup-only and its
        // unknown cutoff is the earliest supported bound, never the old 24h
        // maximum that would reopen the closed window.
        (await ExecuteAsync(
            stack,
            string.Join(
                '\n',
                "SELECT count(*) FROM orders.\"Orders\"",
                "WHERE \"Id\" = $1",
                "  AND \"CheckoutLookupOnlyAt\" IS NOT NULL",
                "  AND \"CheckoutCreateDeadline\" IS NOT NULL",
                "  AND \"CheckoutCreateDeadline\" = \"LastCheckoutAttemptAt\" + interval '1 hour'",
                "  AND \"CheckoutCreateDeadline\" < now()"),
            cancellationToken,
            checkout.OrderId).ConfigureAwait(true)).ShouldBe(1);
        stack.Stripe.CreateCount(checkout.OrderId).ShouldBe(1);
        stack.Stripe.SessionCreateAttemptCount(checkout.OrderId).ShouldBe(1);

        // The deferred job resolves the attempt by lookup and rebinds the
        // original provider session without a second POST.
        _ = await NudgeCheckoutJobAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        _ = await AwaitBoundProviderSessionAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        stack.Stripe.CreateCount(checkout.OrderId).ShouldBe(1);
        stack.Stripe.SessionCreateAttemptCount(checkout.OrderId).ShouldBe(1);
        (await Db.TextAsync(
            connectionString,
            """SELECT "CheckoutProviderSessionId" FROM orders."Orders" WHERE "Id" = $1""",
            cancellationToken,
            checkout.OrderId).ConfigureAwait(true)).ShouldBe(boundSession);
    }

    /// <summary>An ambiguous already-applied closure row keeps its marker through the later repair migration.</summary>
    /// <returns>The forward-correction assertion task.</returns>
    [Fact]
    public async Task EarlierRevisionMigrationIsCorrectedForward()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var stack = await CommerceStack.StartAsync(keycloak, cancellationToken).ConfigureAwait(true);
        var token = (await keycloak.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true)).AccessToken;
        using var customer = new CommerceHttp(stack.CustomerGatewayAddress);
        var checkout = await CreateOrderAsync(customer, token, cancellationToken).ConfigureAwait(true);
        var connectionString = stack.Postgres.Orders.ConnectionString;
        var boundSession = await AwaitBoundProviderSessionAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        await WaitForInitialVerificationToResettleAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);

        await stack.StopOrdersAsync(cancellationToken).ConfigureAwait(true);
        await SeedPredecessorAsync().ConfigureAwait(true);
        await MigrateAndStartOrdersAsync(stack, cancellationToken).ConfigureAwait(true);

        async Task SeedPredecessorAsync()
        {
            // Model a database that already ran the broad closure: the ambiguous
            // unbound attempt carries its lookup-only marker and an open original
            // cutoff. The later repair migration has not run yet.
            _ = await ExecuteAsync(
                stack,
                string.Join(
                    '\n',
                    "WITH reset AS (",
                    "    UPDATE orders.\"Orders\"",
                    "    SET \"CheckoutProviderSessionId\" = NULL,",
                    "        \"CheckoutUrl\" = NULL,",
                    "        \"CheckoutExpiresAt\" = NULL,",
                    "        \"CheckoutSessionBoundAt\" = NULL,",
                    "        \"CheckoutLeaseToken\" = NULL,",
                    "        \"CheckoutLeaseUntil\" = NULL,",
                    "        \"CheckoutCreateForbiddenAt\" = NULL,",
                    "        \"CheckoutLookupOnlyAt\" = date_trunc('second', now()),",
                    "        \"CheckoutCreateAttempts\" = 1,",
                    "        \"CheckoutRecoveryWindowStart\" = NULL,",
                    "        \"CheckoutRecoveryWindowEnd\" = NULL,",
                    "        \"CheckoutRecoveryCursor\" = NULL,",
                    "        \"CheckoutRecoverySessionId\" = NULL,",
                    "        \"CheckoutRecoverySubscriptionId\" = NULL,",
                    "        \"CheckoutLastErrorCategory\" = NULL,",
                    "        \"CheckoutRequestedAt\" = date_trunc('second', now()) - interval '3 hours',",
                    "        \"LastCheckoutAttemptAt\" = date_trunc('second', now()) - interval '2 hours',",
                    "        \"CheckoutCreateDeadline\" = date_trunc('second', now()) + interval '20 minutes'",
                    "    WHERE \"Id\" = $1",
                    "    RETURNING 1",
                    ")",
                    "SELECT count(*) FROM reset"),
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true);

            // Only the later repair migration is pending; the broad closure
            // stays recorded exactly as an already-applied database has it.
            (await ExecuteAsync(
                stack,
                """WITH removed AS (DELETE FROM "__EFMigrationsHistory" WHERE "MigrationId" = $1 RETURNING 1) SELECT count(*) FROM removed""",
                cancellationToken,
                "20261209030000_RestoreProvableNoDispatchCheckout").ConfigureAwait(true)).ShouldBe(1);

            // Keep the job outside the worker's claim window so the migrated
            // state is asserted before any recovery attempt starts.
            _ = await ExecuteAsync(
                stack,
                string.Join(
                    '\n',
                    "WITH requeued AS (",
                    "    UPDATE orders.\"ReconciliationJobs\"",
                    "    SET \"Status\" = 1,",
                    "        \"DueAt\" = now() + interval '1 hour',",
                    "        \"LeaseToken\" = NULL,",
                    "        \"LeaseUntil\" = NULL,",
                    "        \"CompletedAt\" = NULL",
                    "    WHERE \"OrderId\" = $1 AND \"Kind\" = 1 AND \"IsDeleted\" = FALSE",
                    "    RETURNING 1",
                    ")",
                    "SELECT count(*) FROM requeued"),
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true);
        }

        // The repair migration ran before any claim, but the ambiguous row is
        // not provable: it keeps its marker while both migration IDs stay
        // recorded and no POST may have been dispatched.
        (await ExecuteAsync(
            stack,
            """SELECT count(*) FROM "__EFMigrationsHistory" WHERE "MigrationId" = $1""",
            cancellationToken,
            "20261209030000_RestoreProvableNoDispatchCheckout").ConfigureAwait(true)).ShouldBe(1);
        (await ExecuteAsync(
            stack,
            """SELECT count(*) FROM "__EFMigrationsHistory" WHERE "MigrationId" = $1""",
            cancellationToken,
            "20261209020000_CloseLegacyCheckoutCreateWindows").ConfigureAwait(true)).ShouldBe(1);
        (await Db.ScalarAsync(
            connectionString,
            """SELECT count(*) FROM orders."Orders" WHERE "Id" = $1 AND "CheckoutLookupOnlyAt" IS NOT NULL""",
            cancellationToken,
            checkout.OrderId).ConfigureAwait(true)).ShouldBe(1);
        stack.Stripe.CreateCount(checkout.OrderId).ShouldBe(1);
        stack.Stripe.SessionCreateAttemptCount(checkout.OrderId).ShouldBe(1);

        // The deferred claim resolves the attempt by lookup and rebinds the
        // original provider session without a second POST.
        _ = await NudgeCheckoutJobAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        _ = await AwaitBoundProviderSessionAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        stack.Stripe.CreateCount(checkout.OrderId).ShouldBe(1);
        stack.Stripe.SessionCreateAttemptCount(checkout.OrderId).ShouldBe(1);
        (await Db.TextAsync(
            connectionString,
            """SELECT "CheckoutProviderSessionId" FROM orders."Orders" WHERE "Id" = $1""",
            cancellationToken,
            checkout.OrderId).ConfigureAwait(true)).ShouldBe(boundSession);
    }

    /// <summary>An already-applied broad closure is repaired forward so the provable no-dispatch attempt can create.</summary>
    /// <returns>The already-applied repair create assertion task.</returns>
    [Fact]
    public async Task AlreadyAppliedMigrationRestoresProvableNoDispatchCreate()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var stack = await CommerceStack.StartAsync(keycloak, cancellationToken).ConfigureAwait(true);
        var token = (await keycloak.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true)).AccessToken;
        using var customer = new CommerceHttp(stack.CustomerGatewayAddress);
        var checkout = await CreateOrderAsync(customer, token, cancellationToken).ConfigureAwait(true);
        var connectionString = stack.Postgres.Orders.ConnectionString;
        _ = await AwaitBoundProviderSessionAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        await WaitForInitialVerificationToResettleAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);

        await stack.StopOrdersAsync(cancellationToken).ConfigureAwait(true);
        await SeedPredecessorAsync().ConfigureAwait(true);
        await MigrateAndStartOrdersAsync(stack, cancellationToken).ConfigureAwait(true);

        async Task SeedPredecessorAsync()
        {
            // Model a database that already ran the broad closure: the provable
            // no-dispatch attempt is unbound and marked lookup-only even though
            // its lease is released, no provider veto exists and the original
            // cutoff is still open. The later repair migration has not run yet.
            _ = await ExecuteAsync(
                stack,
                string.Join(
                    '\n',
                    "WITH reset AS (",
                    "    UPDATE orders.\"Orders\"",
                    "    SET \"CheckoutProviderSessionId\" = NULL,",
                    "        \"CheckoutUrl\" = NULL,",
                    "        \"CheckoutExpiresAt\" = NULL,",
                    "        \"CheckoutSessionBoundAt\" = NULL,",
                    "        \"CheckoutLeaseToken\" = NULL,",
                    "        \"CheckoutLeaseUntil\" = NULL,",
                    "        \"CheckoutCreateForbiddenAt\" = NULL,",
                    "        \"CheckoutLookupOnlyAt\" = date_trunc('second', now()),",
                    "        \"CheckoutCreateAttempts\" = 1,",
                    "        \"CheckoutRecoveryWindowStart\" = NULL,",
                    "        \"CheckoutRecoveryWindowEnd\" = NULL,",
                    "        \"CheckoutRecoveryCursor\" = NULL,",
                    "        \"CheckoutRecoverySessionId\" = NULL,",
                    "        \"CheckoutRecoverySubscriptionId\" = NULL,",
                    "        \"CheckoutLastErrorCategory\" = 'create_not_dispatched',",
                    "        \"CheckoutRequestedAt\" = date_trunc('second', now()) - interval '3 hours',",
                    "        \"LastCheckoutAttemptAt\" = date_trunc('second', now()) - interval '1 hour',",
                    "        \"CheckoutCreateDeadline\" = date_trunc('second', now()) + interval '20 minutes'",
                    "    WHERE \"Id\" = $1",
                    "    RETURNING 1",
                    ")",
                    "SELECT count(*) FROM reset"),
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true);

            // Keep the old closure recorded and remove only the later repair so
            // the restart applies exactly the pending forward migration.
            (await ExecuteAsync(
                stack,
                """WITH removed AS (DELETE FROM "__EFMigrationsHistory" WHERE "MigrationId" = $1 RETURNING 1) SELECT count(*) FROM removed""",
                cancellationToken,
                "20261209030000_RestoreProvableNoDispatchCheckout").ConfigureAwait(true)).ShouldBe(1);

            // Keep the job outside the worker's claim window so the migrated
            // state is asserted before any recovery attempt starts.
            _ = await ExecuteAsync(
                stack,
                string.Join(
                    '\n',
                    "WITH requeued AS (",
                    "    UPDATE orders.\"ReconciliationJobs\"",
                    "    SET \"Status\" = 1,",
                    "        \"DueAt\" = now() + interval '1 hour',",
                    "        \"LeaseToken\" = NULL,",
                    "        \"LeaseUntil\" = NULL,",
                    "        \"CompletedAt\" = NULL",
                    "    WHERE \"OrderId\" = $1 AND \"Kind\" = 1 AND \"IsDeleted\" = FALSE",
                    "    RETURNING 1",
                    ")",
                    "SELECT count(*) FROM requeued"),
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true);

            // The database still looks exactly like one that recorded the broad
            // closure: the old marker and old ID are present and the repair ID
            // is absent.
            (await Db.ScalarAsync(
                connectionString,
                """SELECT count(*) FROM orders."Orders" WHERE "Id" = $1 AND "CheckoutLookupOnlyAt" IS NOT NULL""",
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true)).ShouldBe(1);
            (await ExecuteAsync(
                stack,
                """SELECT count(*) FROM "__EFMigrationsHistory" WHERE "MigrationId" = $1""",
                cancellationToken,
                "20261209020000_CloseLegacyCheckoutCreateWindows").ConfigureAwait(true)).ShouldBe(1);
            (await ExecuteAsync(
                stack,
                """SELECT count(*) FROM "__EFMigrationsHistory" WHERE "MigrationId" = $1""",
                cancellationToken,
                "20261209030000_RestoreProvableNoDispatchCheckout").ConfigureAwait(true)).ShouldBe(0);

            // A real provider with no session for the order: a later create is
            // a genuinely new POST instead of an idempotent replay.
            stack.Stripe.ForgetProviderSession(checkout.OrderId);
            stack.Stripe.SessionCreateAttemptCount(checkout.OrderId).ShouldBe(0);
            stack.Stripe.CreateCount(checkout.OrderId).ShouldBe(0);
        }

        // The repair migration ran before any claim: the marker is cleared, the
        // old closure ID stays recorded, and the original open cutoff remains.
        (await ExecuteAsync(
            stack,
            """SELECT count(*) FROM "__EFMigrationsHistory" WHERE "MigrationId" = $1""",
            cancellationToken,
            "20261209030000_RestoreProvableNoDispatchCheckout").ConfigureAwait(true)).ShouldBe(1);
        (await ExecuteAsync(
            stack,
            """SELECT count(*) FROM "__EFMigrationsHistory" WHERE "MigrationId" = $1""",
            cancellationToken,
            "20261209020000_CloseLegacyCheckoutCreateWindows").ConfigureAwait(true)).ShouldBe(1);
        (await Db.ScalarAsync(
            connectionString,
            """SELECT count(*) FROM orders."Orders" WHERE "Id" = $1 AND "CheckoutLookupOnlyAt" IS NULL AND "CheckoutCreateDeadline" > now()""",
            cancellationToken,
            checkout.OrderId).ConfigureAwait(true)).ShouldBe(1);
        stack.Stripe.SessionCreateAttemptCount(checkout.OrderId).ShouldBe(0);
        stack.Stripe.CreateCount(checkout.OrderId).ShouldBe(0);

        // The deferred claim takes the real create path because the provider
        // has no session for the order; lookup cannot adopt anything.
        _ = await NudgeCheckoutJobAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        await BoundedWait.UntilAsync(
            _ => Task.FromResult(stack.Stripe.SessionCreateAttemptCount(checkout.OrderId) == 1),
            TimeSpan.FromSeconds(90),
            "The provable no-dispatch upgrade did not create a provider session.",
            cancellationToken).ConfigureAwait(true);
        var createdSession = await AwaitBoundProviderSessionAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        stack.Stripe.CreateCount(checkout.OrderId).ShouldBe(1);
        stack.Stripe.State(checkout.OrderId).SessionId.ShouldBe(createdSession);
        (await Db.ScalarAsync(
            connectionString,
            """SELECT count(*) FROM orders."Orders" WHERE "Id" = $1 AND "CheckoutLookupOnlyAt" IS NULL""",
            cancellationToken,
            checkout.OrderId).ConfigureAwait(true)).ShouldBe(1);
    }

    /// <summary>A fixed recovery window alone keeps the already-applied lookup-only marker and is resolved by lookup.</summary>
    /// <returns>The recovery-window lookup assertion task.</returns>
    [Fact]
    public async Task RecoveryWindowOnlyStateStaysLookupOnly()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var stack = await CommerceStack.StartAsync(keycloak, cancellationToken).ConfigureAwait(true);
        var token = (await keycloak.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true)).AccessToken;
        using var customer = new CommerceHttp(stack.CustomerGatewayAddress);
        var checkout = await CreateOrderAsync(customer, token, cancellationToken).ConfigureAwait(true);
        var connectionString = stack.Postgres.Orders.ConnectionString;
        var boundSession = await AwaitBoundProviderSessionAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        await WaitForInitialVerificationToResettleAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);

        await stack.StopOrdersAsync(cancellationToken).ConfigureAwait(true);
        await SeedPredecessorAsync().ConfigureAwait(true);
        await MigrateAndStartOrdersAsync(stack, cancellationToken).ConfigureAwait(true);

        async Task SeedPredecessorAsync()
        {
            // Model an already-applied closure whose only durable lookup evidence
            // is one half of the fixed recovery window. The recorded attempt
            // reported a pre-dispatch failure and its cutoff is still open, so
            // only the window makes the attempt ambiguous and the repair must
            // keep the marker.
            _ = await ExecuteAsync(
                stack,
                string.Join(
                    '\n',
                    "WITH reset AS (",
                    "    UPDATE orders.\"Orders\"",
                    "    SET \"CheckoutProviderSessionId\" = NULL,",
                    "        \"CheckoutUrl\" = NULL,",
                    "        \"CheckoutExpiresAt\" = NULL,",
                    "        \"CheckoutSessionBoundAt\" = NULL,",
                    "        \"CheckoutLeaseToken\" = NULL,",
                    "        \"CheckoutLeaseUntil\" = NULL,",
                    "        \"CheckoutCreateForbiddenAt\" = NULL,",
                    "        \"CheckoutLookupOnlyAt\" = date_trunc('second', now()),",
                    "        \"CheckoutCreateAttempts\" = 1,",
                    "        \"CheckoutRecoveryWindowStart\" = date_trunc('second', now()) - interval '3 hours',",
                    "        \"CheckoutRecoveryWindowEnd\" = NULL,",
                    "        \"CheckoutRecoveryCursor\" = NULL,",
                    "        \"CheckoutRecoverySessionId\" = NULL,",
                    "        \"CheckoutRecoverySubscriptionId\" = NULL,",
                    "        \"CheckoutLastErrorCategory\" = 'create_not_dispatched',",
                    "        \"CheckoutRequestedAt\" = date_trunc('second', now()) - interval '3 hours',",
                    "        \"LastCheckoutAttemptAt\" = date_trunc('second', now()) - interval '2 hours',",
                    "        \"CheckoutCreateDeadline\" = date_trunc('second', now()) + interval '20 minutes'",
                    "    WHERE \"Id\" = $1",
                    "    RETURNING 1",
                    ")",
                    "SELECT count(*) FROM reset"),
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true);

            // Only the later repair migration is pending; the old closure stays
            // recorded exactly as an already-applied database has it.
            (await ExecuteAsync(
                stack,
                """WITH removed AS (DELETE FROM "__EFMigrationsHistory" WHERE "MigrationId" = $1 RETURNING 1) SELECT count(*) FROM removed""",
                cancellationToken,
                "20261209030000_RestoreProvableNoDispatchCheckout").ConfigureAwait(true)).ShouldBe(1);

            // Keep the job outside the worker's claim window so the migrated
            // state can be asserted before any recovery attempt starts.
            _ = await ExecuteAsync(
                stack,
                string.Join(
                    '\n',
                    "WITH requeued AS (",
                    "    UPDATE orders.\"ReconciliationJobs\"",
                    "    SET \"Status\" = 1,",
                    "        \"DueAt\" = now() + interval '1 hour',",
                    "        \"LeaseToken\" = NULL,",
                    "        \"LeaseUntil\" = NULL,",
                    "        \"CompletedAt\" = NULL",
                    "    WHERE \"OrderId\" = $1 AND \"Kind\" = 1 AND \"IsDeleted\" = FALSE",
                    "    RETURNING 1",
                    ")",
                    "SELECT count(*) FROM requeued"),
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true);

            // The database still looks exactly like one that recorded the broad
            // closure plus a recovery window: the marker and the old closure ID
            // are present and only the repair ID is absent.
            (await Db.ScalarAsync(
                connectionString,
                """SELECT count(*) FROM orders."Orders" WHERE "Id" = $1 AND "CheckoutLookupOnlyAt" IS NOT NULL""",
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true)).ShouldBe(1);
            (await ExecuteAsync(
                stack,
                """SELECT count(*) FROM "__EFMigrationsHistory" WHERE "MigrationId" = $1""",
                cancellationToken,
                "20261209020000_CloseLegacyCheckoutCreateWindows").ConfigureAwait(true)).ShouldBe(1);
            (await ExecuteAsync(
                stack,
                """SELECT count(*) FROM "__EFMigrationsHistory" WHERE "MigrationId" = $1""",
                cancellationToken,
                "20261209030000_RestoreProvableNoDispatchCheckout").ConfigureAwait(true)).ShouldBe(0);
        }

        // The repair migration ran before any claim, but the window alone makes
        // the attempt ambiguous: the marker and the old closure ID stay recorded.
        (await ExecuteAsync(
            stack,
            """SELECT count(*) FROM "__EFMigrationsHistory" WHERE "MigrationId" = $1""",
            cancellationToken,
            "20261209030000_RestoreProvableNoDispatchCheckout").ConfigureAwait(true)).ShouldBe(1);
        (await ExecuteAsync(
            stack,
            """SELECT count(*) FROM "__EFMigrationsHistory" WHERE "MigrationId" = $1""",
            cancellationToken,
            "20261209020000_CloseLegacyCheckoutCreateWindows").ConfigureAwait(true)).ShouldBe(1);
        (await Db.ScalarAsync(
            connectionString,
            """SELECT count(*) FROM orders."Orders" WHERE "Id" = $1 AND "CheckoutLookupOnlyAt" IS NOT NULL""",
            cancellationToken,
            checkout.OrderId).ConfigureAwait(true)).ShouldBe(1);
        stack.Stripe.CreateCount(checkout.OrderId).ShouldBe(1);
        stack.Stripe.SessionCreateAttemptCount(checkout.OrderId).ShouldBe(1);

        // The deferred claim resolves the attempt by lookup and rebinds the
        // original provider session without a second POST.
        _ = await NudgeCheckoutJobAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        _ = await AwaitBoundProviderSessionAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        stack.Stripe.CreateCount(checkout.OrderId).ShouldBe(1);
        stack.Stripe.SessionCreateAttemptCount(checkout.OrderId).ShouldBe(1);
        (await Db.TextAsync(
            connectionString,
            """SELECT "CheckoutProviderSessionId" FROM orders."Orders" WHERE "Id" = $1""",
            cancellationToken,
            checkout.OrderId).ConfigureAwait(true)).ShouldBe(boundSession);
        (await Db.ScalarAsync(
            connectionString,
            """SELECT count(*) FROM orders."Orders" WHERE "Id" = $1 AND "CheckoutLookupOnlyAt" IS NOT NULL""",
            cancellationToken,
            checkout.OrderId).ConfigureAwait(true)).ShouldBe(1);
    }

    /// <summary>A database that began before the deadline migration re-runs the full closure and restores the provable create.</summary>
    /// <returns>The predecessor-sequence create assertion task.</returns>
    [Fact]
    public async Task FullPredecessorSequenceRestoresProvableNoDispatchCreate()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var stack = await CommerceStack.StartAsync(keycloak, cancellationToken).ConfigureAwait(true);
        var token = (await keycloak.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true)).AccessToken;
        using var customer = new CommerceHttp(stack.CustomerGatewayAddress);
        var checkout = await CreateOrderAsync(customer, token, cancellationToken).ConfigureAwait(true);
        var connectionString = stack.Postgres.Orders.ConnectionString;
        _ = await AwaitBoundProviderSessionAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        await WaitForInitialVerificationToResettleAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);

        await stack.StopOrdersAsync(cancellationToken).ConfigureAwait(true);
        await SeedPredecessorAsync().ConfigureAwait(true);
        await MigrateAndStartOrdersAsync(stack, cancellationToken).ConfigureAwait(true);

        async Task SeedPredecessorAsync()
        {
            // Model a database created before the deadline/lookup-only
            // migration: the two columns never existed, the single attempt
            // recorded a released pre-dispatch failure with no provider veto,
            // no recovery window and no scan evidence, and the cutoff derived
            // from its attempt instant is still open.
            _ = await ExecuteAsync(
                stack,
                string.Join(
                    '\n',
                    "WITH reset AS (",
                    "    UPDATE orders.\"Orders\"",
                    "    SET \"CheckoutProviderSessionId\" = NULL,",
                    "        \"CheckoutUrl\" = NULL,",
                    "        \"CheckoutExpiresAt\" = NULL,",
                    "        \"CheckoutSessionBoundAt\" = NULL,",
                    "        \"CheckoutLeaseToken\" = NULL,",
                    "        \"CheckoutLeaseUntil\" = NULL,",
                    "        \"CheckoutCreateForbiddenAt\" = NULL,",
                    "        \"CheckoutCreateAttempts\" = 1,",
                    "        \"CheckoutRecoveryWindowStart\" = NULL,",
                    "        \"CheckoutRecoveryWindowEnd\" = NULL,",
                    "        \"CheckoutRecoveryCursor\" = NULL,",
                    "        \"CheckoutRecoverySessionId\" = NULL,",
                    "        \"CheckoutRecoverySubscriptionId\" = NULL,",
                    "        \"CheckoutLastErrorCategory\" = 'create_not_dispatched',",
                    "        \"CheckoutRequestedAt\" = date_trunc('second', now()) - interval '3 hours',",
                    "        \"LastCheckoutAttemptAt\" = date_trunc('second', now()) - interval '10 minutes'",
                    "    WHERE \"Id\" = $1",
                    "    RETURNING 1",
                    ")",
                    "SELECT count(*) FROM reset"),
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true);

            _ = await Db.ExecuteAsync(
                connectionString,
                """ALTER TABLE orders."Orders" DROP COLUMN IF EXISTS "CheckoutCreateDeadline";""",
                cancellationToken).ConfigureAwait(true);
            _ = await Db.ExecuteAsync(
                connectionString,
                """ALTER TABLE orders."Orders" DROP COLUMN IF EXISTS "CheckoutLookupOnlyAt";""",
                cancellationToken).ConfigureAwait(true);

            // Remove only the three later IDs; the forbidden-create predecessor
            // and every earlier migration stay recorded so the restart re-runs
            // the whole closure sequence over the predecessor schema.
            (await ExecuteAsync(
                stack,
                """WITH removed AS (DELETE FROM "__EFMigrationsHistory" WHERE "MigrationId" IN ($1, $2, $3) RETURNING 1) SELECT count(*) FROM removed""",
                cancellationToken,
                "20261209010000_AddCheckoutCreateDeadlineAndLookupOnly",
                "20261209020000_CloseLegacyCheckoutCreateWindows",
                "20261209030000_RestoreProvableNoDispatchCheckout").ConfigureAwait(true)).ShouldBe(3);

            // Keep the job outside the worker's claim window so the migrated
            // state can be asserted before any recovery attempt starts.
            _ = await ExecuteAsync(
                stack,
                string.Join(
                    '\n',
                    "WITH requeued AS (",
                    "    UPDATE orders.\"ReconciliationJobs\"",
                    "    SET \"Status\" = 1,",
                    "        \"DueAt\" = now() + interval '1 hour',",
                    "        \"LeaseToken\" = NULL,",
                    "        \"LeaseUntil\" = NULL,",
                    "        \"CompletedAt\" = NULL",
                    "    WHERE \"OrderId\" = $1 AND \"Kind\" = 1 AND \"IsDeleted\" = FALSE",
                    "    RETURNING 1",
                    ")",
                    "SELECT count(*) FROM requeued"),
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true);

            // A real provider with no session for the order: a later create is
            // a genuinely new POST instead of an idempotent replay.
            stack.Stripe.ForgetProviderSession(checkout.OrderId);
            stack.Stripe.SessionCreateAttemptCount(checkout.OrderId).ShouldBe(0);
            stack.Stripe.CreateCount(checkout.OrderId).ShouldBe(0);

            // The predecessor schema carries none of the later IDs while the
            // forbidden-create migration remains recorded.
            (await ExecuteAsync(
                stack,
                """SELECT count(*) FROM "__EFMigrationsHistory" WHERE "MigrationId" IN ($1, $2, $3)""",
                cancellationToken,
                "20261209010000_AddCheckoutCreateDeadlineAndLookupOnly",
                "20261209020000_CloseLegacyCheckoutCreateWindows",
                "20261209030000_RestoreProvableNoDispatchCheckout").ConfigureAwait(true)).ShouldBe(0);
            (await ExecuteAsync(
                stack,
                """SELECT count(*) FROM "__EFMigrationsHistory" WHERE "MigrationId" = $1""",
                cancellationToken,
                "20261209000000_AddCheckoutCreateForbidden").ConfigureAwait(true)).ShouldBe(1);
        }

        // All three later migrations ran in order: the closure is recorded
        // forward, the earlier IDs survive, the repair cleared the marker and
        // the cutoff backfilled from the attempt instant is still open.
        (await ExecuteAsync(
            stack,
            """SELECT count(*) FROM "__EFMigrationsHistory" WHERE "MigrationId" IN ($1, $2, $3)""",
            cancellationToken,
            "20261209010000_AddCheckoutCreateDeadlineAndLookupOnly",
            "20261209020000_CloseLegacyCheckoutCreateWindows",
            "20261209030000_RestoreProvableNoDispatchCheckout").ConfigureAwait(true)).ShouldBe(3);
        (await ExecuteAsync(
            stack,
            """SELECT count(*) FROM "__EFMigrationsHistory" WHERE "MigrationId" = $1""",
            cancellationToken,
            "20261209000000_AddCheckoutCreateForbidden").ConfigureAwait(true)).ShouldBe(1);
        (await Db.ScalarAsync(
            connectionString,
            string.Join(
                '\n',
                "SELECT count(*) FROM orders.\"Orders\"",
                "WHERE \"Id\" = $1",
                "  AND \"CheckoutLookupOnlyAt\" IS NULL",
                "  AND \"CheckoutCreateDeadline\" IS NOT NULL",
                "  AND \"CheckoutCreateDeadline\" = \"LastCheckoutAttemptAt\" + interval '1 hour'",
                "  AND \"CheckoutCreateDeadline\" > now()"),
            cancellationToken,
            checkout.OrderId).ConfigureAwait(true)).ShouldBe(1);
        stack.Stripe.SessionCreateAttemptCount(checkout.OrderId).ShouldBe(0);
        stack.Stripe.CreateCount(checkout.OrderId).ShouldBe(0);

        // The deferred claim takes the real create path because the provider
        // has no session for the order; lookup cannot adopt anything.
        _ = await NudgeCheckoutJobAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        await BoundedWait.UntilAsync(
            _ => Task.FromResult(stack.Stripe.SessionCreateAttemptCount(checkout.OrderId) == 1),
            TimeSpan.FromSeconds(90),
            "The predecessor-sequence upgrade did not create a provider session.",
            cancellationToken).ConfigureAwait(true);
        var createdSession = await AwaitBoundProviderSessionAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        stack.Stripe.CreateCount(checkout.OrderId).ShouldBe(1);
        stack.Stripe.State(checkout.OrderId).SessionId.ShouldBe(createdSession);
        (await Db.TextAsync(
            connectionString,
            """SELECT "CheckoutProviderSessionId" FROM orders."Orders" WHERE "Id" = $1""",
            cancellationToken,
            checkout.OrderId).ConfigureAwait(true)).ShouldBe(createdSession);
    }

    /// <summary>A cutoff fixed under a short setting stays closed after a longer restart.</summary>
    /// <returns>The persisted short-cutoff assertion task.</returns>
    [Fact]
    public async Task ShortConfiguredCutoffSurvivesLongerRestart()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var stack = await keycloak.StackAsync(cancellationToken).ConfigureAwait(true);
        var token = (await keycloak.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true)).AccessToken;
        using var customer = new CommerceHttp(stack.CustomerGatewayAddress);
        var connectionString = stack.Postgres.Orders.ConnectionString;
        try
        {
            await stack.RestartOrdersWithProviderWorkAsync(
                leaseSeconds: 60,
                ambiguityHours: 1,
                cancellationToken).ConfigureAwait(true);
            var checkout = await CreateOrderAsync(customer, token, cancellationToken).ConfigureAwait(true);
            var boundSession = await AwaitBoundProviderSessionAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);

            var attemptAt = await Db.TimestampAsync(
                connectionString,
                """SELECT "LastCheckoutAttemptAt" FROM orders."Orders" WHERE "Id" = $1""",
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true);
            var createDeadline = await Db.TimestampAsync(
                connectionString,
                """SELECT "CheckoutCreateDeadline" FROM orders."Orders" WHERE "Id" = $1""",
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true);
            _ = attemptAt.ShouldNotBeNull();
            _ = createDeadline.ShouldNotBeNull();
            var cutoff = createDeadline.Value - attemptAt.Value;
            cutoff.ShouldBeGreaterThan(TimeSpan.FromMinutes(55));
            cutoff.ShouldBeLessThan(TimeSpan.FromMinutes(65));
            cutoff.ShouldBeLessThan(TimeSpan.FromHours(2));

            await stack.StopOrdersAsync(cancellationToken).ConfigureAwait(true);
            try
            {
                // Shift the persisted one-hour cutoff two hours back so it is
                // already expired; the restart's 24h setting must not reopen it.
                _ = await ExecuteAsync(
                    stack,
                    string.Join(
                        '\n',
                        "WITH shifted AS (",
                        "    UPDATE orders.\"Orders\"",
                        "    SET \"CheckoutProviderSessionId\" = NULL,",
                        "        \"CheckoutUrl\" = NULL,",
                        "        \"CheckoutExpiresAt\" = NULL,",
                        "        \"CheckoutSessionBoundAt\" = NULL,",
                        "        \"CheckoutLeaseToken\" = NULL,",
                        "        \"CheckoutLeaseUntil\" = NULL,",
                        "        \"CheckoutCreateForbiddenAt\" = NULL,",
                        "        \"CheckoutCreateAttempts\" = 1,",
                        "        \"CheckoutRecoveryWindowStart\" = NULL,",
                        "        \"CheckoutRecoveryWindowEnd\" = NULL,",
                        "        \"CheckoutRecoveryCursor\" = NULL,",
                        "        \"CheckoutRecoverySessionId\" = NULL,",
                        "        \"CheckoutRecoverySubscriptionId\" = NULL,",
                        "        \"CheckoutLookupOnlyAt\" = NULL,",
                        "        \"CheckoutRequestedAt\" = \"CheckoutRequestedAt\" - interval '2 hours',",
                        "        \"LastCheckoutAttemptAt\" = \"LastCheckoutAttemptAt\" - interval '2 hours',",
                        "        \"CheckoutCreateDeadline\" = \"CheckoutCreateDeadline\" - interval '2 hours'",
                        "    WHERE \"Id\" = $1",
                        "    RETURNING 1",
                        ")",
                        "SELECT count(*) FROM shifted"),
                    cancellationToken,
                    checkout.OrderId).ConfigureAwait(true);
                _ = await RequeueCheckoutJobAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
                await stack.RestartOrdersWithProviderWorkAsync(
                    leaseSeconds: 60,
                    ambiguityHours: 24,
                    cancellationToken).ConfigureAwait(true);
            }
            catch
            {
                if (!stack.Orders.IsRunning)
                {
                    await stack.StartOrdersAsync(CancellationToken.None).ConfigureAwait(true);
                }

                throw;
            }

            await BoundedWait.UntilAsync(
                async probe => await Db.ScalarAsync(
                    connectionString,
                    """SELECT count(*) FROM orders."Orders" WHERE "Id" = $1 AND "CheckoutLookupOnlyAt" IS NOT NULL""",
                    probe,
                    checkout.OrderId).ConfigureAwait(true) == 1,
                TimeSpan.FromSeconds(90),
                "The persisted short cutoff did not survive the longer restart.",
                cancellationToken).ConfigureAwait(true);
            _ = await AwaitBoundProviderSessionAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
            stack.Stripe.CreateCount(checkout.OrderId).ShouldBe(1);
            stack.Stripe.SessionCreateAttemptCount(checkout.OrderId).ShouldBe(1);
            (await Db.TextAsync(
                connectionString,
                """SELECT "CheckoutProviderSessionId" FROM orders."Orders" WHERE "Id" = $1""",
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true)).ShouldBe(boundSession);
        }
        finally
        {
            stack.Stripe.ResetPauses();
            await stack.RestartOrdersWithStandardWorkAsync(CancellationToken.None).ConfigureAwait(true);
        }
    }

    private static async Task ResetToInnerWindowCreateAsync(
        CommerceStack stack,
        Guid orderId,
        CancellationToken cancellationToken)
    {
        // Inside the durable retention window, with no binding, lease or
        // recovery evidence, the next claim must take the real create path.
        _ = await ExecuteAsync(
            stack,
            string.Join(
                '\n',
                "WITH reset AS (",
                "    UPDATE orders.\"Orders\"",
                "    SET \"CheckoutProviderSessionId\" = NULL,",
                "        \"CheckoutUrl\" = NULL,",
                "        \"CheckoutExpiresAt\" = NULL,",
                "        \"CheckoutSessionBoundAt\" = NULL,",
                "        \"CheckoutLeaseToken\" = NULL,",
                "        \"CheckoutLeaseUntil\" = NULL,",
                "        \"CheckoutCreateForbiddenAt\" = NULL,",
                "        \"CheckoutLookupOnlyAt\" = NULL,",
                "        \"CheckoutCreateAttempts\" = 1,",
                "        \"CheckoutRecoveryWindowStart\" = NULL,",
                "        \"CheckoutRecoveryWindowEnd\" = NULL,",
                "        \"CheckoutRecoveryCursor\" = NULL,",
                "        \"CheckoutRecoverySessionId\" = NULL,",
                "        \"CheckoutRecoverySubscriptionId\" = NULL,",
                "        \"CheckoutLastErrorCategory\" = NULL,",
                "        \"CheckoutRequestedAt\" = now() - interval '2 hours',",
                "        \"LastCheckoutAttemptAt\" = now() - interval '1 minute',",
                "        \"CheckoutCreateDeadline\" = now() + interval '23 hours'",
                "    WHERE \"Id\" = $1",
                "    RETURNING 1",
                ")",
                "SELECT count(*) FROM reset"),
            cancellationToken,
            orderId).ConfigureAwait(true);
    }

    private static Task WaitForInitialVerificationToResettleAsync(
        CommerceStack stack,
        Guid orderId,
        CancellationToken cancellationToken) =>
        BoundedWait.UntilAsync(
            async probe => await Db.ScalarAsync(
                stack.Postgres.Orders.ConnectionString,
                """SELECT count(*) FROM orders."ReconciliationJobs" WHERE "OrderId" = $1 AND "Kind" = 2 AND "Status" = 1 AND "DueAt" <= now() + interval '1 minute'""",
                probe,
                orderId).ConfigureAwait(true) == 0,
            TimeSpan.FromSeconds(30),
            "The initial payment verification job did not settle before the pause was armed.",
            cancellationToken);

    private static async Task<string> AwaitBoundProviderSessionAsync(
        CommerceStack stack,
        Guid orderId,
        CancellationToken cancellationToken)
    {
        var connectionString = stack.Postgres.Orders.ConnectionString;
        await BoundedWait.UntilAsync(
            _ => Task.FromResult(stack.Stripe.CreateCount(orderId) == 1),
            TimeSpan.FromSeconds(30),
            "The provider checkout was not created.",
            cancellationToken).ConfigureAwait(true);
        await BoundedWait.UntilAsync(
            async probe => await Db.ScalarAsync(
                connectionString,
                """SELECT count(*) FROM orders."Orders" WHERE "Id" = $1 AND "CheckoutProviderSessionId" IS NOT NULL""",
                probe,
                orderId).ConfigureAwait(true) == 1,
            TimeSpan.FromSeconds(30),
            "The binding did not persist the provider session.",
            cancellationToken).ConfigureAwait(true);
        var boundSession = await Db.TextAsync(
            connectionString,
            """SELECT "CheckoutProviderSessionId" FROM orders."Orders" WHERE "Id" = $1""",
            cancellationToken,
            orderId).ConfigureAwait(true);
        boundSession.ShouldBe(stack.Stripe.State(orderId).SessionId);
        return boundSession!;
    }

    private static async Task ExpireCheckoutAndRequeueCreateAsync(
        CommerceStack stack,
        Guid orderId,
        CancellationToken cancellationToken,
        (DateTimeOffset Start, DateTimeOffset End)? recoveryWindow = null)
    {
        // A supplied window sets both the durable first-attempt anchor and the
        // provider scan range, isolating the scenario from unrelated sessions.
        var windowColumns = recoveryWindow is null
            ? "        \"CheckoutRecoveryWindowStart\" = NULL,\n        \"CheckoutRecoveryWindowEnd\" = NULL,"
            : "        \"CheckoutRecoveryWindowStart\" = $2,\n        \"CheckoutRecoveryWindowEnd\" = $3,";

        var expireSql = string.Join(
            '\n',
            "WITH expired AS (",
            "    UPDATE orders.\"Orders\"",
            "    SET \"CheckoutProviderSessionId\" = NULL,",
            "        \"CheckoutUrl\" = NULL,",
            "        \"CheckoutExpiresAt\" = NULL,",
            "        \"CheckoutSessionBoundAt\" = NULL,",
            "        \"CheckoutLeaseToken\" = NULL,",
            "        \"CheckoutLeaseUntil\" = NULL,",
            windowColumns,
            "        \"CheckoutRecoveryCursor\" = NULL,",
            "        \"CheckoutRecoverySessionId\" = NULL,",
            "        \"CheckoutRecoverySubscriptionId\" = NULL,",
            "        \"CheckoutRequestedAt\" = now() - interval '25 hours',",
            "        \"LastCheckoutAttemptAt\" = now() - interval '25 hours'",
            "    WHERE \"Id\" = $1",
            "    RETURNING 1",
            ")",
            "SELECT count(*) FROM expired");
        _ = recoveryWindow is { } window
            ? await ExecuteAsync(stack, expireSql, cancellationToken, orderId, window.Start, window.End).ConfigureAwait(true)
            : await ExecuteAsync(stack, expireSql, cancellationToken, orderId).ConfigureAwait(true);

        var requeueSql = string.Join(
            '\n',
            "WITH requeued AS (",
            "    UPDATE orders.\"ReconciliationJobs\"",
            "    SET \"Status\" = 1,",
            "        \"DueAt\" = now(),",
            "        \"LeaseToken\" = NULL,",
            "        \"LeaseUntil\" = NULL,",
            "        \"CompletedAt\" = NULL",
            "    WHERE \"OrderId\" = $1 AND \"Kind\" = 1 AND \"IsDeleted\" = FALSE",
            "    RETURNING 1",
            ")",
            "SELECT count(*) FROM requeued");
        _ = await ExecuteAsync(stack, requeueSql, cancellationToken, orderId).ConfigureAwait(true);
    }

    private static async Task ExpireCheckoutAndRequeueCreateInsideWindowAsync(
        CommerceStack stack,
        Guid orderId,
        CancellationToken cancellationToken)
    {
        // The durable first-attempt anchor stays one hour old, so the create
        // window is still open; only provider evidence may forbid the replay.
        var expireSql = string.Join(
            '\n',
            "WITH expired AS (",
            "    UPDATE orders.\"Orders\"",
            "    SET \"CheckoutProviderSessionId\" = NULL,",
            "        \"CheckoutUrl\" = NULL,",
            "        \"CheckoutExpiresAt\" = NULL,",
            "        \"CheckoutSessionBoundAt\" = NULL,",
            "        \"CheckoutLeaseToken\" = NULL,",
            "        \"CheckoutLeaseUntil\" = NULL,",
            "        \"CheckoutRecoveryWindowStart\" = NULL,",
            "        \"CheckoutRecoveryWindowEnd\" = NULL,",
            "        \"CheckoutRecoveryCursor\" = NULL,",
            "        \"CheckoutRecoverySessionId\" = NULL,",
            "        \"CheckoutRecoverySubscriptionId\" = NULL,",
            "        \"CheckoutRequestedAt\" = now() - interval '2 hours',",
            "        \"LastCheckoutAttemptAt\" = now() - interval '1 hour'",
            "    WHERE \"Id\" = $1",
            "    RETURNING 1",
            ")",
            "SELECT count(*) FROM expired");
        _ = await ExecuteAsync(stack, expireSql, cancellationToken, orderId).ConfigureAwait(true);

        var requeueSql = string.Join(
            '\n',
            "WITH requeued AS (",
            "    UPDATE orders.\"ReconciliationJobs\"",
            "    SET \"Status\" = 1,",
            "        \"DueAt\" = now(),",
            "        \"LeaseToken\" = NULL,",
            "        \"LeaseUntil\" = NULL,",
            "        \"CompletedAt\" = NULL",
            "    WHERE \"OrderId\" = $1 AND \"Kind\" = 1 AND \"IsDeleted\" = FALSE",
            "    RETURNING 1",
            ")",
            "SELECT count(*) FROM requeued");
        _ = await ExecuteAsync(stack, requeueSql, cancellationToken, orderId).ConfigureAwait(true);
    }

    private static Task WaitForCheckoutJobAsync(
        CommerceStack stack,
        Guid orderId,
        int expectedStatus,
        string expectedCategory,
        CancellationToken cancellationToken) =>
        BoundedWait.UntilAsync(
            async probe => await Db.ScalarAsync(
                stack.Postgres.Orders.ConnectionString,
                """SELECT count(*) FROM orders."ReconciliationJobs" WHERE "OrderId" = $1 AND "Kind" = 1 AND "Status" = $2 AND "LastErrorCategory" = $3""",
                probe,
                orderId,
                (long)expectedStatus,
                expectedCategory).ConfigureAwait(true) == 1,
            TimeSpan.FromSeconds(90),
            string.Create(
                CultureInfo.InvariantCulture,
                $"The checkout job did not record {expectedStatus}/{expectedCategory}."),
            cancellationToken);

    private static async Task<string> WaitForRecoveryCursorAsync(
        CommerceStack stack,
        Guid orderId,
        string prefix,
        string because,
        CancellationToken cancellationToken)
    {
        string? cursor = null;
        await BoundedWait.UntilAsync(
            async probe =>
            {
                cursor = await Db.TextAsync(
                    stack.Postgres.Orders.ConnectionString,
                    """SELECT "CheckoutRecoveryCursor" FROM orders."Orders" WHERE "Id" = $1""",
                    probe,
                    orderId).ConfigureAwait(true);
                return cursor?.StartsWith(prefix, StringComparison.Ordinal) == true;
            },
            TimeSpan.FromSeconds(180),
            because,
            cancellationToken).ConfigureAwait(true);
        return cursor!;
    }

    private static Task<long> NudgeCheckoutJobAsync(
        CommerceStack stack,
        Guid orderId,
        CancellationToken cancellationToken) =>
        ExecuteAsync(
            stack,
            """WITH due AS (UPDATE orders."ReconciliationJobs" SET "DueAt" = now(), "LeaseToken" = NULL, "LeaseUntil" = NULL WHERE "OrderId" = $1 AND "Kind" = 1 AND "Status" = 1 RETURNING 1) SELECT count(*) FROM due""",
            cancellationToken,
            orderId);

    private static Task<long> RequeueCheckoutJobAsync(
        CommerceStack stack,
        Guid orderId,
        CancellationToken cancellationToken) =>
        ExecuteAsync(
            stack,
            """WITH requeued AS (UPDATE orders."ReconciliationJobs" SET "Status" = 1, "DueAt" = now(), "LeaseToken" = NULL, "LeaseUntil" = NULL, "CompletedAt" = NULL WHERE "OrderId" = $1 AND "Kind" = 1 AND "IsDeleted" = FALSE RETURNING 1) SELECT count(*) FROM requeued""",
            cancellationToken,
            orderId);

    private static async Task AssertCheckoutUnboundWithoutSecondCreateAsync(
        CommerceStack stack,
        Guid orderId,
        CancellationToken cancellationToken)
    {
        var connectionString = stack.Postgres.Orders.ConnectionString;
        (await Db.ScalarAsync(
            connectionString,
            """SELECT count(*) FROM orders."Orders" WHERE "Id" = $1 AND "CheckoutProviderSessionId" IS NULL""",
            cancellationToken,
            orderId).ConfigureAwait(true)).ShouldBe(1);
        stack.Stripe.CreateCount(orderId).ShouldBe(1);
        stack.Stripe.SessionCreateAttemptCount(orderId).ShouldBe(1);
    }

    private static async Task AssertCheckoutBoundAsync(
        CommerceStack stack,
        Guid orderId,
        string expectedSessionId,
        CancellationToken cancellationToken)
    {
        var connectionString = stack.Postgres.Orders.ConnectionString;
        await BoundedWait.UntilAsync(
            async probe => string.Equals(
                await Db.TextAsync(
                    connectionString,
                    """SELECT "CheckoutProviderSessionId" FROM orders."Orders" WHERE "Id" = $1""",
                    probe,
                    orderId).ConfigureAwait(true),
                expectedSessionId,
                StringComparison.Ordinal),
            TimeSpan.FromSeconds(90),
            "The intent did not adopt the verified provider session.",
            cancellationToken).ConfigureAwait(true);
        stack.Stripe.CreateCount(orderId).ShouldBe(1);
        stack.Stripe.SessionCreateAttemptCount(orderId).ShouldBe(1);
    }

    private static async Task ReplayOrderIntentAsync(
        CommerceHttp customer,
        string token,
        Checkout checkout,
        bool expectUsableUrl,
        CancellationToken cancellationToken)
    {
        var replay = await customer.PostAsync(
            "/v1/commerce/orders",
            token,
            new JsonObject { ["basketRevision"] = checkout.BasketRevision },
            cancellationToken,
            new Dictionary<string, string>(StringComparer.Ordinal) { ["Idempotency-Key"] = checkout.IdempotencyKey }).ConfigureAwait(true);
        replay.Status.ShouldBe(HttpStatusCode.Created, replay.Body);
        var json = replay.Json();
        Guid.Parse(json["order"]!["orderId"]!.GetValue<string>()).ShouldBe(checkout.OrderId);
        if (expectUsableUrl)
        {
            _ = json["checkoutUrl"].ShouldNotBeNull();
        }
        else
        {
            json["checkoutUrl"].ShouldBeNull();
        }
    }

    private static async Task AssertRecoveredCheckoutCompletesOnceAsync(
        CommerceStack stack,
        Guid orderId,
        CancellationToken cancellationToken)
    {
        stack.Stripe.State(orderId).CreateCount.ShouldBe(1);
        stack.Stripe.SessionCreateAttemptCount(orderId).ShouldBe(1);
        (await Db.ScalarAsync(
            stack.Postgres.Orders.ConnectionString,
            """SELECT count(*) FROM orders."ReconciliationJobs" WHERE "OrderId" = $1 AND "Kind" = 2 AND "Status" = 1""",
            cancellationToken,
            orderId).ConfigureAwait(true)).ShouldBe(1);

        stack.Stripe.MarkPaid(orderId, DateTimeOffset.UtcNow.AddMonths(1));
        await WaitPaidAfterVerificationNudgeAsync(stack, orderId, cancellationToken).ConfigureAwait(true);
        stack.Stripe.State(orderId).CreateCount.ShouldBe(1);
    }

    /// <summary>An expired bound checkout URL is withheld without replacing or recreating the order.</summary>
    /// <returns>The expired-URL assertion task.</returns>
    [Fact]
    public async Task ExpiredBoundCheckoutUrlIsWithheldWithoutSecondCreate()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var stack = await keycloak.StackAsync(cancellationToken).ConfigureAwait(true);
        var token = (await keycloak.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true)).AccessToken;
        using var customer = new CommerceHttp(stack.CustomerGatewayAddress);
        var checkout = await CreateOrderAsync(customer, token, cancellationToken).ConfigureAwait(true);
        var connectionString = stack.Postgres.Orders.ConnectionString;
        var headers = new Dictionary<string, string>(StringComparer.Ordinal) { ["Idempotency-Key"] = checkout.IdempotencyKey };
        var body = new JsonObject { ["basketRevision"] = checkout.BasketRevision };

        await BoundedWait.UntilAsync(
            async probe => await Db.ScalarAsync(
                connectionString,
                """SELECT count(*) FROM orders."Orders" WHERE "Id" = $1 AND "CheckoutProviderSessionId" IS NOT NULL AND "CheckoutExpiresAt" IS NOT NULL""",
                probe,
                checkout.OrderId).ConfigureAwait(true) == 1,
            TimeSpan.FromSeconds(30),
            "The binding did not persist the provider session expiry.",
            cancellationToken).ConfigureAwait(true);
        stack.Stripe.CreateCount(checkout.OrderId).ShouldBe(1);

        _ = await ExecuteAsync(
            stack,
            """WITH shifted AS (UPDATE orders."Orders" SET "CheckoutExpiresAt" = now() + interval '2 hours' WHERE "Id" = $1 RETURNING 1) SELECT count(*) FROM shifted""",
            cancellationToken,
            checkout.OrderId).ConfigureAwait(true);
        var usable = await customer.PostAsync("/v1/commerce/orders", token, body, cancellationToken, headers).ConfigureAwait(true);
        usable.Status.ShouldBe(HttpStatusCode.Created, usable.Body);
        Guid.Parse(usable.Json()["order"]!["orderId"]!.GetValue<string>()).ShouldBe(checkout.OrderId);
        _ = usable.Json()["checkoutUrl"].ShouldNotBeNull();

        _ = await ExecuteAsync(
            stack,
            """WITH shifted AS (UPDATE orders."Orders" SET "CheckoutExpiresAt" = now() - interval '1 hour' WHERE "Id" = $1 RETURNING 1) SELECT count(*) FROM shifted""",
            cancellationToken,
            checkout.OrderId).ConfigureAwait(true);
        var expired = await customer.PostAsync("/v1/commerce/orders", token, body, cancellationToken, headers).ConfigureAwait(true);
        expired.Status.ShouldBe(HttpStatusCode.Created, expired.Body);
        Guid.Parse(expired.Json()["order"]!["orderId"]!.GetValue<string>()).ShouldBe(checkout.OrderId);
        expired.Json()["checkoutUrl"].ShouldBeNull();
        stack.Stripe.CreateCount(checkout.OrderId).ShouldBe(1);
        (await Db.ScalarAsync(
            connectionString,
            """SELECT count(*) FROM orders."ReconciliationJobs" WHERE "OrderId" = $1 AND "Kind" = 1 AND "Status" = 1""",
            cancellationToken,
            checkout.OrderId).ConfigureAwait(true)).ShouldBe(0);
    }

#pragma warning restore SA1202
    private static async Task<Checkout> CreateOrderAsync(
        CommerceHttp customer,
        string token,
        CancellationToken cancellationToken)
    {
        var basket = await CommerceFlow.PutBasketAsync(
            customer,
            token,
            CommerceTestConfiguration.SharedOfferId,
            [],
            cancellationToken).ConfigureAwait(true);
        var key = Guid.NewGuid().ToString("D");
        var created = await customer.PostAsync(
            "/v1/commerce/orders",
            token,
            new JsonObject { ["basketRevision"] = basket.Revision },
            cancellationToken,
            new Dictionary<string, string>(StringComparer.Ordinal) { ["Idempotency-Key"] = key }).ConfigureAwait(true);
        created.Status.ShouldBe(HttpStatusCode.Created, created.Body);
        var json = created.Json();
        var order = json["order"]!.AsObject();
        return new Checkout(
            Guid.Parse(order["orderId"]!.GetValue<string>()),
            Guid.Parse(order["subscriptionId"]!.GetValue<string>()),
            order,
            json["checkoutUrl"]?.GetValue<string>(),
            basket.TotalMinor,
            key,
            basket.Revision);
    }

    private static Task<long> ExecuteAsync(
        CommerceStack stack,
        string sql,
        CancellationToken cancellationToken,
        params object?[] parameters) =>
        Db.ScalarAsync(stack.Postgres.Orders.ConnectionString, sql, cancellationToken, parameters);

    private static Task<long> ForgeJobLeaseAsync(
        CommerceStack stack,
        Guid jobId,
        Guid token,
        CancellationToken cancellationToken)
    {
        var sql = string.Join(
            '\n',
            "WITH leased AS (",
            "    UPDATE orders.\"ReconciliationJobs\"",
            "    SET \"LeaseToken\" = $2, \"LeaseUntil\" = now() + interval '5 minutes'",
            "    WHERE \"Id\" = $1 AND \"Status\" = 1 AND \"IsDeleted\" = FALSE",
            "    RETURNING 1",
            ")",
            "SELECT count(*) FROM leased");
        return ExecuteAsync(stack, sql, cancellationToken, jobId, token);
    }

    private static Task<string?> PaymentFenceSnapshotAsync(
        NpgsqlDataSource dataSource,
        Guid orderId,
        CancellationToken cancellationToken) =>
        ProviderReconciliationLeaseTestHelpers.SnapshotAsync(
            dataSource,
            """SELECT jsonb_build_array("PaymentStatus", "Revision", "DesiredRevision", "PaidThrough", "PaymentVerifiedAt", "PaymentObservedAt", "CheckoutProviderSessionId", "ProviderSubscriptionId", "ProviderMode")::text FROM orders."Orders" WHERE "Id" = $1""",
            cancellationToken,
            orderId);

    private static Task WaitPaidAfterVerificationNudgeAsync(
        CommerceStack stack,
        Guid orderId,
        CancellationToken cancellationToken) =>
        BoundedWait.UntilAsync(
            async probe =>
            {
                _ = await Db.ScalarAsync(
                    stack.Postgres.Orders.ConnectionString,
                    """WITH nudged AS (UPDATE orders."ReconciliationJobs" SET "DueAt" = now() WHERE "OrderId" = $1 AND "Kind" = 2 AND "Status" = 1 AND "IsDeleted" = FALSE RETURNING 1) SELECT count(*) FROM nudged""",
                    probe,
                    orderId).ConfigureAwait(true);
                return await Db.ScalarAsync(
                    stack.Postgres.Orders.ConnectionString,
                    """SELECT "PaymentStatus" FROM orders."Orders" WHERE "Id" = $1""",
                    probe,
                    orderId).ConfigureAwait(true) == 2;
            },
            TimeSpan.FromSeconds(90),
            "The durable payment verification did not commit the paid period without a webhook.",
            cancellationToken);

    private static async Task<Guid> CreateConcurrentIntentAsync(
        CommerceHttp customer,
        string token,
        JsonObject body,
        Dictionary<string, string> headers,
        CancellationToken cancellationToken)
    {
        var responses = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => customer.PostAsync(
            "/v1/commerce/orders",
            token,
            body,
            cancellationToken,
            headers))).ConfigureAwait(true);
        foreach (var response in responses)
        {
            response.Status.ShouldBe(HttpStatusCode.Created, response.Body);
        }

        var orderIds = responses.Select(response => Guid.Parse(response.Json()["order"]!["orderId"]!.GetValue<string>())).Distinct().ToArray();
        orderIds.Length.ShouldBe(1);
        return orderIds.Single();
    }

    private static async Task AssertIdempotencyConflictsAsync(
        CommerceHttp customer,
        string token,
        JsonObject body,
        Dictionary<string, string> headers,
        uint changedRevision,
        CancellationToken cancellationToken)
    {
        var changed = await customer.PostAsync(
            "/v1/commerce/orders",
            token,
            new JsonObject { ["basketRevision"] = changedRevision },
            cancellationToken,
            headers).ConfigureAwait(true);
        changed.Status.ShouldBe(HttpStatusCode.Conflict);
        changed.Code().ShouldBe("idempotency_conflict");

        var stale = await customer.PostAsync(
            "/v1/commerce/orders",
            token,
            body,
            cancellationToken,
            new Dictionary<string, string>(StringComparer.Ordinal) { ["Idempotency-Key"] = Guid.NewGuid().ToString("D") }).ConfigureAwait(true);
        stale.Status.ShouldBe(HttpStatusCode.Conflict);
        stale.Code().ShouldBe("stale_revision");
    }

    private static async Task AssertEmptyBasketRejectsOrderAsync(CommerceHttp customer, string token, CancellationToken cancellationToken)
    {
        var current = await customer.GetAsync("/v1/commerce/basket", token, cancellationToken).ConfigureAwait(true);
        current.Status.ShouldBe(HttpStatusCode.OK);
        var revision = current.Json()["revision"]!.GetValue<uint>();
        var cleared = await customer.PutAsync(
            "/v1/commerce/basket",
            token,
            new JsonObject { ["selection"] = null, ["expectedRevision"] = revision },
            cancellationToken).ConfigureAwait(true);
        cleared.Status.ShouldBe(HttpStatusCode.OK);
        cleared.Json()["selection"].ShouldBeNull();
        var emptyRevision = cleared.Json()["revision"]!.GetValue<uint>();
        var empty = await customer.PostAsync(
            "/v1/commerce/orders",
            token,
            new JsonObject { ["basketRevision"] = emptyRevision },
            cancellationToken,
            new Dictionary<string, string>(StringComparer.Ordinal) { ["Idempotency-Key"] = Guid.NewGuid().ToString("D") }).ConfigureAwait(true);
        empty.Status.ShouldBe(HttpStatusCode.Conflict);
        empty.Code().ShouldBe("invalid_transition");
    }

    private static async Task AssertNoLicenseAsync(
        CommerceStack stack,
        CommerceHttp customer,
        CommerceHttp admin,
        StaffAccount staffAccount,
        string customerToken,
        string staffToken,
        Guid tenantId,
        Guid orderId,
        string expectedStatus,
        CancellationToken cancellationToken)
    {
        _ = staffAccount;
        await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(true);
        var projection = await CommerceFlow.CustomerOrderAsync(customer, customerToken, orderId, cancellationToken).ConfigureAwait(true);
        string.Equals((string?)projection["status"], expectedStatus, StringComparison.Ordinal).ShouldBeTrue(projection.ToJsonString());
        projection["license"].ShouldBeNull();
        var adminOrder = await CommerceFlow.AdminOrderAsync(admin, staffToken, tenantId, orderId, cancellationToken).ConfigureAwait(true);
        adminOrder["license"].ShouldBeNull();
        (await Db.ScalarAsync(
            stack.Postgres.Licensing.ConnectionString,
            "SELECT count(*) FROM licensing.license_grants WHERE order_id = $1 AND state = 'active'",
            cancellationToken,
            orderId).ConfigureAwait(true)).ShouldBe(0);
    }
}
