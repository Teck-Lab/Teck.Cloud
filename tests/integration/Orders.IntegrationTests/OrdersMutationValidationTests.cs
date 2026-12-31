using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ErrorOr;
using FluentValidation;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Teck.Cloud.Commerce.Contracts;
using Teck.Cloud.Commerce.Orders.Application.Orders.Features.DecideOrder.V1;
using Teck.Cloud.Commerce.Orders.Application.Orders.Features.GetCustomerOrder.V1;
using Teck.Cloud.Commerce.Orders.Application.Orders.Features.RecordPlacementEvidence.V1;
using Teck.Cloud.Commerce.Orders.Application.Orders.Responses;
using Teck.Cloud.Commerce.Orders.Domain.Common;
using Wolverine;
using Xunit;

namespace Orders.IntegrationTests;

/// <summary>Exercises JSON mutation validation at the owning Orders HTTP boundary.</summary>
/// <param name="fixture">The real Orders host and its isolated dependencies.</param>
public sealed class OrdersMutationValidationTests(OrdersHarnessFixture fixture) : IClassFixture<OrdersHarnessFixture>
{
    /// <summary>Malformed JSON and wrong member types fail before any mutation.</summary>
    /// <returns>The validation assertion task.</returns>
    [Fact]
    public async Task MalformedCommerceMutationsReturnInvalidRequest()
    {
        var account = fixture.Harness.Keycloak.CustomerA;
        await AssertInvalidMutationAsync(account, "basket", """{"expectedRevision":"0","selection":null}""").ConfigureAwait(true);
        await AssertInvalidMutationAsync(account, "basket", $$$"""{"expectedRevision":0,"selection":{"offerId":"{{{CommerceTestConfiguration.SharedOfferId}}}","addOnCodes":[null]}}""").ConfigureAwait(true);
        await AssertInvalidMutationAsync(account, "checkout", "{").ConfigureAwait(true);
        await AssertInvalidMutationAsync(account, "decision", """{"decision":[],"reason":"review","expectedRevision":2}""").ConfigureAwait(true);
        await AssertInvalidMutationAsync(account, "placement-evidence", """{"placementId":true,"evidenceReference":"verified","expectedRevision":2}""").ConfigureAwait(true);
    }

    /// <summary>Every mutation shape rejects undeclared, duplicate or ambiguous members.</summary>
    /// <param name="endpoint">The route receiving the invalid body.</param>
    /// <param name="body">The raw request, preserving exact member spelling and duplicates.</param>
    /// <returns>The validation assertion task.</returns>
    [Theory]
    [InlineData("basket", "")]
    [InlineData("basket", "null")]
    [InlineData("checkout", "null")]
    [InlineData("basket", """{"expectedRevision":null,"selection":null}""")]
    [InlineData("basket", """{"expectedRevision":0}""")]
    [InlineData("basket", """{"ExpectedRevision":0,"selection":null}""")]
    [InlineData("basket", """{"expectedRevision":"0","selection":null}""")]
    [InlineData("basket", """{"expectedRevision":0,"selection":{"offerId":" ","addOnCodes":[]}}""")]
    [InlineData("basket", """{"expectedRevision":0,"expectedRevision":0,"selection":null}""")]
    [InlineData("basket", """{"expectedRevision":0,"selection":{"offerId":"offer","offerId":"offer","addOnCodes":[]}}""")]
    [InlineData("basket", """{"expectedRevision":0,"selection":{"offerId":"offer","addOnCodes":[],"price":1}}""")]
    [InlineData("basket", """{"expectedRevision":0,"selection":{"offerId":"offer","productFamilyId":"postgresql","addOnCodes":[]}}""")]
    [InlineData("basket", """{"expectedRevision":0,"selection":null,"Selection":null}""")]
    [InlineData("checkout", """{"basketRevision":1,"currency":"USD"}""")]
    [InlineData("checkout", """{"basketRevision":1,"productFamilyId":"postgresql"}""")]
    [InlineData("decision", """{"decision":"approve","reason":"review","expectedRevision":1,"actorId":"other"}""")]
    [InlineData("decision", """{"decision":"approve","reason":"review","expectedRevision":1,"productFamilyId":"postgresql"}""")]
    [InlineData("placement-evidence", """{"placementId":"22222222-2222-4222-8222-222222222222","evidenceReference":"verified","expectedRevision":1,"extra":null}""")]
    [InlineData("placement-evidence", """{"placementId":"22222222-2222-4222-8222-222222222222","evidenceReference":"verified","expectedRevision":1,"productFamilyId":"postgresql"}""")]
    public Task InvalidCommerceMutationBodiesAreRejectedBeforeDispatch(string endpoint, string body) =>
        AssertInvalidMutationAsync(
            string.Equals(endpoint, "checkout", StringComparison.Ordinal) ? fixture.Harness.Keycloak.CustomerB : fixture.Harness.Keycloak.CustomerA,
            endpoint,
            body);

    /// <summary>The bound decision body reports exact combined diagnostics, admits a control, denies an invalid request and leaves state unchanged.</summary>
    /// <returns>The combined-decision validation assertion task.</returns>
#pragma warning disable MA0051 // The ordered invalid, denied and admitted decision checks share one seeded order and access witness.
    [Fact]
    public async Task BoundAdminDecisionReportsAllInvalidFieldsWithoutHandlerReads()
    {
        var ct = TestContext.Current.CancellationToken;
        var harness = fixture.Harness;
        var account = harness.Keycloak.CustomerA;
        using var http = harness.Http();
        var customerToken = await harness.CustomerTokenAsync(account, ct).ConfigureAwait(true);
        var checkout = await OrdersFlow.CreatePayableOrderAsync(
            harness,
            http,
            customerToken,
            CommerceTestConfiguration.SharedOfferId,
            [],
            ct).ConfigureAwait(true);
        _ = await OrdersFlow.AwaitBoundProviderSessionAsync(harness, checkout.OrderId, ct).ConfigureAwait(true);
        await OrdersFlow.WaitForInitialVerificationToResettleAsync(harness, checkout.OrderId, ct).ConfigureAwait(true);
        var adminToken = await harness.AdminTokenAsync(harness.Keycloak.StaffFull, ct).ConfigureAwait(true);
        var readOnlyToken = await harness.AdminTokenAsync(harness.Keycloak.StaffReadOnly, ct).ConfigureAwait(true);
        var wrongResourceToken = await harness.AdminTokenAsync(harness.Keycloak.StaffWrongResource, ct).ConfigureAwait(true);
        var path = OrdersFlow.AdminPath(account.TenantId, checkout.OrderId) + "/decision";
        var before = await ReadMutationStateAsync(harness, account, ct).ConfigureAwait(true);
        var readsBefore = harness.Store.Sequence;
        var invalidBody = new JsonObject
        {
            ["decision"] = "maybe",
            ["reason"] = "   ",
            ["expectedRevision"] = 0,
        };

        var (invalid, invalidWork) = await harness.Store.ObserveHttpAsync(http, adminToken, path, invalidBody, ct).ConfigureAwait(true);
        invalid.Status.ShouldBe(HttpStatusCode.BadRequest, invalid.Body);
        invalid.MediaType.ShouldBe("application/problem+json");
        invalid.Code().ShouldBe(CommerceErrorCodes.InvalidRequest, invalid.Body);
        AssertDecisionValidationTriples(invalid.Body);
        var invalidGrant = invalidWork.Grants.ToArray().ShouldHaveSingleItem();
        invalidGrant.Permission.ShouldBe(CommerceAuth.OrdersDecidePermission);
        invalidGrant.TenantCount.ShouldBe(2);
        invalidWork.Commands.ShouldBeEmpty();
        (await ReadMutationStateAsync(harness, account, ct).ConfigureAwait(true)).ShouldBe(before);
        harness.Store.CorrelatedReads(readsBefore, checkout.OrderId).ShouldBeEmpty();

        var (denied, deniedWork) = await harness.Store.ObserveHttpAsync(http, readOnlyToken, path, invalidBody, ct).ConfigureAwait(true);
        denied.Status.ShouldBe(HttpStatusCode.Forbidden, denied.Body);
        denied.Body.Length.ShouldBeGreaterThan(0);
        denied.Code().ShouldBe(CommerceErrorCodes.Forbidden, denied.Body);
        deniedWork.Grants.ShouldBeEmpty();
        deniedWork.DirectoryCalls.ShouldBe(0);
        deniedWork.Commands.ShouldBeEmpty();
        (await ReadMutationStateAsync(harness, account, ct).ConfigureAwait(true)).ShouldBe(before);

        var (umaDenied, umaDeniedWork) = await harness.Store.ObserveHttpAsync(http, wrongResourceToken, path, invalidBody, ct).ConfigureAwait(true);
        umaDenied.Status.ShouldBe(HttpStatusCode.Forbidden, umaDenied.Body);
        umaDenied.MediaType.ShouldBe("application/problem+json");
        umaDenied.Code().ShouldBe(CommerceErrorCodes.Forbidden, umaDenied.Body);
        umaDeniedWork.Grants.ShouldBeEmpty();
        umaDeniedWork.DirectoryCalls.ShouldBe(0);
        umaDeniedWork.Commands.ShouldBeEmpty();
        (await ReadMutationStateAsync(harness, account, ct).ConfigureAwait(true)).ShouldBe(before);

        var revision = checked((uint)await Db.ScalarAsync(
            harness.Postgres.Orders.ConnectionString,
            """SELECT "Revision" FROM orders."Orders" WHERE "Id" = $1""",
            ct,
            checkout.OrderId).ConfigureAwait(true));
        var admittedReason = "  " + new string('r', 512) + "  ";
        var admittedBody = new JsonObject
        {
            ["decision"] = "approve",
            ["reason"] = admittedReason,
            ["expectedRevision"] = revision,
        };
        var (admitted, admittedWork) = await harness.Store.ObserveHttpAsync(http, adminToken, path, admittedBody, ct).ConfigureAwait(true);
        admitted.Status.ShouldBe(HttpStatusCode.OK, admitted.Body);
        admittedWork.Commands.ShouldNotBeEmpty();
        var audit = await Db.TextAsync(
            harness.Postgres.Orders.ConnectionString,
            """SELECT "Reason" FROM orders."OrderAudit" WHERE "OrderId" = $1 AND "Action" = 1""",
            ct,
            checkout.OrderId).ConfigureAwait(true);
        audit.ShouldBe(new string('r', 512));
        var afterAdmitted = await ReadMutationStateAsync(harness, account, ct).ConfigureAwait(true);
        string.Equals(afterAdmitted, before, StringComparison.Ordinal).ShouldBeFalse();
    }
#pragma warning restore MA0051

    /// <summary>The tenant-bound bus validates trimmed limits before admitting valid decision and evidence commands.</summary>
    /// <returns>The local-bus trimmed-limit assertion task.</returns>
#pragma warning disable MA0051 // Decision and placement parity checks share one scoped bus and tenant.
    [Fact]
    public async Task TenantBoundBusUsesTrimmedLengthLimitsForDecisionAndPlacement()
    {
        var ct = TestContext.Current.CancellationToken;
        var harness = fixture.Harness;
        await using var scope = harness.Orders.Application.Services.CreateAsyncScope();
        var bus = scope.ServiceProvider.GetRequiredService<IMessageBus>();
        var tenant = harness.Keycloak.TenantOneId.ToString("D");
        var actor = harness.Keycloak.StaffFull.SubjectId;
        var orderId = Guid.NewGuid();
        var paddedReason = "  " + new string('r', 512) + "  ";
        var decision = await bus.InvokeForTenantAsync<ErrorOr<AdminOrderDto>>(
            tenant,
            new DecideOrderCommand(tenant, orderId, Decision.Approve, paddedReason, 1, actor),
            ct).ConfigureAwait(true);
        decision.IsError.ShouldBeTrue();
        decision.FirstError.Code.ShouldBe("not_found");

        var overlongReason = new string('r', 513);
        var reasonFailure = await Should.ThrowAsync<ValidationException>(() => bus.InvokeForTenantAsync<ErrorOr<AdminOrderDto>>(
            tenant,
            new DecideOrderCommand(tenant, orderId, Decision.Approve, overlongReason, 1, actor),
            ct)).ConfigureAwait(true);
        reasonFailure.Errors.ShouldContain(error => string.Equals(error.PropertyName, "Reason", StringComparison.OrdinalIgnoreCase));

        var paddedReference = "  " + new string('e', 512) + "  ";
        var placement = await bus.InvokeForTenantAsync<ErrorOr<AdminOrderDto>>(
            tenant,
            new RecordPlacementEvidenceCommand(tenant, orderId, Guid.NewGuid().ToString("D"), paddedReference, 1, actor),
            ct).ConfigureAwait(true);
        placement.IsError.ShouldBeTrue();
        placement.FirstError.Code.ShouldBe("not_found");

        var overlongReference = new string('e', 513);
        var referenceFailure = await Should.ThrowAsync<ValidationException>(() => bus.InvokeForTenantAsync<ErrorOr<AdminOrderDto>>(
            tenant,
            new RecordPlacementEvidenceCommand(tenant, orderId, Guid.NewGuid().ToString("D"), overlongReference, 1, actor),
            ct)).ConfigureAwait(true);
        referenceFailure.Errors.ShouldContain(error => string.Equals(error.PropertyName, "EvidenceReference", StringComparison.OrdinalIgnoreCase));
    }
#pragma warning restore MA0051

    /// <summary>Putting a basket without a revision and with a blank offer reports both transport and value errors without dispatch.</summary>
    /// <returns>The combined basket validation assertion task.</returns>
    [Fact]
    public Task PutBasketMissingRevisionAndBlankOfferReportsBothErrors() =>
        AssertBasketRejectedWithoutDispatchAsync(
            new JsonObject
            {
                ["expectedRevision"] = null,
                ["selection"] = new JsonObject
                {
                    ["offerId"] = " ",
                    ["addOnCodes"] = new JsonArray(),
                },
            },
            ["expectedRevision", "selection.offerId"]);

    /// <summary>A valid revision with a blank offer and null add-ons preserves both baseline diagnostics.</summary>
    /// <returns>The combined basket validation assertion task.</returns>
    [Fact]
    public Task PutBasketValidRevisionBlankOfferAndNullAddOnsReportsBothErrors() =>
        AssertBasketRejectedWithoutDispatchAsync(
            new JsonObject
            {
                ["expectedRevision"] = 0,
                ["selection"] = new JsonObject
                {
                    ["offerId"] = " ",
                    ["addOnCodes"] = null,
                },
            },
            ["selection.addOnCodes", "selection.offerId"]);

    /// <summary>A transport-valid blank offer reports one Application validation error without duplicate dispatch validation.</summary>
    /// <returns>The single basket validation assertion task.</returns>
    [Fact]
    public Task PutBasketValidTransportBlankOfferReportsSingleError() =>
        AssertBasketRejectedWithoutDispatchAsync(
            new JsonObject
            {
                ["expectedRevision"] = 0,
                ["selection"] = new JsonObject
                {
                    ["offerId"] = " ",
                    ["addOnCodes"] = new JsonArray(),
                },
            },
            ["selection.offerId"]);

    /// <summary>The tenant-bound Orders bus validates before handler work and admits valid queries.</summary>
    /// <returns>The bus validation assertion task.</returns>
    [Fact]
    public async Task TenantBoundBusValidationRejectsBeforeHandlerAndAcceptsValidQuery()
    {
        var ct = TestContext.Current.CancellationToken;
        var harness = fixture.Harness;
        await using var scope = harness.Orders.Application.Services.CreateAsyncScope();
        var bus = scope.ServiceProvider.GetRequiredService<IMessageBus>();
        var tenant = harness.Keycloak.TenantOneId.ToString("D");
        var subject = harness.Keycloak.CustomerA.SubjectId;
        var before = harness.Store.Sequence;

        var failure = await Should.ThrowAsync<ValidationException>(() => bus.InvokeForTenantAsync<ErrorOr<CustomerOrderDto>>(
            tenant,
            new GetCustomerOrderQuery(tenant, subject, Guid.Empty),
            ct)).ConfigureAwait(true);
        failure.Errors.ShouldContain(error => string.Equals(error.PropertyName, "OrderId", StringComparison.OrdinalIgnoreCase));
        harness.Store.CorrelatedReads(before, Guid.Empty).ShouldBeEmpty();

        var validId = Guid.NewGuid();
        var valid = await bus.InvokeForTenantAsync<ErrorOr<CustomerOrderDto>>(
            tenant,
            new GetCustomerOrderQuery(tenant, subject, validId),
            ct).ConfigureAwait(true);
        valid.IsError.ShouldBeTrue();
        harness.Store.CorrelatedReads(before, validId).ShouldNotBeEmpty();
    }

    /// <summary>Kestrel's request-body limit stays a client error instead of becoming a dependency 503.</summary>
    /// <returns>The transport status assertion task.</returns>
    [Fact]
    public async Task OversizedCheckoutBodyPreservesPayloadTooLargeStatus()
    {
        var ct = TestContext.Current.CancellationToken;
        var harness = fixture.Harness;
        using var http = harness.Http();
        var token = await harness.CustomerTokenAsync(harness.Keycloak.CustomerA, ct).ConfigureAwait(true);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/commerce/orders")
        {
            Content = new StringContent(new string(' ', 2048) + """{"basketRevision":0}""", Encoding.UTF8, "application/json"),
        };
        request.Headers.Add(OrdersStoreObserver.RequestBodyLimitHeader, "1024");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await token.IssueAsync(ct).ConfigureAwait(true));
        using var response = await http.Client.SendAsync(request, ct).ConfigureAwait(true);
        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(true);
        response.StatusCode.ShouldBe(HttpStatusCode.RequestEntityTooLarge, body);
        body.ShouldNotContain(CommerceErrorCodes.DependencyUnavailable, Case.Insensitive);
    }

    /// <summary>Missing limits default normally. Explicit invalid values must not silently become 25.</summary>
    /// <param name="admin">Whether to use the staff route.</param>
    /// <returns>The paging contract assertion task.</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OrderPageLimitsAreValidated(bool admin)
    {
        var ct = TestContext.Current.CancellationToken;
        var harness = fixture.Harness;
        using var http = harness.Http();
        var account = harness.Keycloak.CustomerA;
        var token = admin
            ? await harness.AdminTokenAsync(harness.Keycloak.StaffFull, ct).ConfigureAwait(true)
            : await harness.CustomerTokenAsync(account, ct).ConfigureAwait(true);
        var path = admin ? $"/v1/admin/commerce/tenants/{account.TenantId}/orders" : "/v1/commerce/orders";
        foreach (var query in new[] { string.Empty, "?limit=1", "?limit=100" })
        {
            var valid = await http.GetAsync(path + query, token, ct).ConfigureAwait(true);
            valid.Status.ShouldBe(HttpStatusCode.OK, valid.Body);
        }

        foreach (var limit in new[] { string.Empty, "0", "101", "-1", "abc", "4294967296", "1&limit=2" })
        {
            var invalid = await http.GetAsync(path + "?limit=" + limit, token, ct).ConfigureAwait(true);
            invalid.Status.ShouldBe(HttpStatusCode.BadRequest, limit);
            invalid.Code().ShouldBe(CommerceErrorCodes.InvalidRequest);
            invalid.Json()["errors"]!.AsArray().Count.ShouldBeGreaterThan(0);
        }

        var emptyId = await http.GetAsync($"{path}/{Guid.Empty:D}", token, ct).ConfigureAwait(true);
        emptyId.Status.ShouldBe(HttpStatusCode.BadRequest);
    }

    /// <summary>The native CreatedAt link points at the authorized order resource, including on replay.</summary>
    /// <returns>The create and read assertion task.</returns>
    [Fact]
    public async Task CheckoutReturnsLocationAndUsesOnlyTheHeaderForIdempotency()
    {
        var ct = TestContext.Current.CancellationToken;
        var harness = fixture.Harness;
        using var http = harness.Http();

        // Isolate asynchronous checkout writes from the mutation snapshots taken for tenant one.
        var token = await harness.CustomerTokenAsync(harness.Keycloak.CustomerC, ct).ConfigureAwait(true);
        var basket = await OrdersFlow.PutBasketAsync(http, token, CommerceTestConfiguration.SharedOfferId, [], ct).ConfigureAwait(true);
        var key = Guid.NewGuid().ToString("D");
        const string path = "/v1/commerce/orders";
        var body = new System.Text.Json.Nodes.JsonObject { ["basketRevision"] = basket.Revision };
        var missing = await http.PostAsync(path, token, body, ct).ConfigureAwait(true);
        missing.Status.ShouldBe(HttpStatusCode.BadRequest);
        var injected = new System.Text.Json.Nodes.JsonObject { ["basketRevision"] = basket.Revision, ["idempotencyKey"] = key };
        var bodyOnly = await http.PostAsync(path, token, injected, ct).ConfigureAwait(true);
        bodyOnly.Status.ShouldBe(HttpStatusCode.BadRequest);
        bodyOnly.Body.ShouldNotContain(key);
        var invalid = await http.PostAsync(path, token, body, ct, new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Idempotency-Key"] = "private-value",
        }).ConfigureAwait(true);
        invalid.Status.ShouldBe(HttpStatusCode.BadRequest);
        invalid.Body.ShouldNotContain("private-value");

        var multiple = await http.PostAsync(
            path,
            token,
            new System.Text.Json.Nodes.JsonObject { ["basketRevision"] = null },
            ct,
            new Dictionary<string, string>(StringComparer.Ordinal) { ["Idempotency-Key"] = "private-value" }).ConfigureAwait(true);
        multiple.Status.ShouldBe(HttpStatusCode.BadRequest);
        multiple.Body.ShouldNotContain("private-value");
        var errors = multiple.Json()["errors"]!.AsArray();
        errors.Count.ShouldBe(2);
        var fields = errors.Select(error => error!["name"]!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
        fields.Contains("Idempotency-Key").ShouldBeTrue();
        fields.Contains("basketRevision").ShouldBeTrue();

        string? location = null;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await token.IssueAsync(ct).ConfigureAwait(true));
            request.Headers.Add("Idempotency-Key", key);
            using var response = await http.Client.SendAsync(request, ct).ConfigureAwait(true);
            response.StatusCode.ShouldBe(HttpStatusCode.Created);
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(true));
            var id = json.RootElement.GetProperty("order").GetProperty("orderId").GetGuid();
            location ??= $"{path}/{id:D}";
            response.Headers.Location?.OriginalString.ShouldBe(location);
        }

        (await http.GetAsync(location!, token, ct).ConfigureAwait(true)).Status.ShouldBe(HttpStatusCode.OK);
    }

    private static void AssertDecisionValidationTriples(string body)
    {
        using var problem = JsonDocument.Parse(body);
        problem.RootElement.GetProperty("status").GetInt32().ShouldBe(400);
        problem.RootElement.GetProperty("code").GetString().ShouldBe(CommerceErrorCodes.InvalidRequest);
        var errors = problem.RootElement.GetProperty("errors").EnumerateArray()
            .ToDictionary(
                error => error.GetProperty("name").GetString() ?? string.Empty,
                error => (Reason: error.GetProperty("reason").GetString() ?? string.Empty, Code: error.GetProperty("code").GetString() ?? string.Empty),
                StringComparer.Ordinal);
        errors.Keys.ShouldBe(["decision", "reason", "expectedRevision"], ignoreOrder: true);
        errors["decision"].ShouldBe(("The supplied value is invalid.", CommerceErrorCodes.InvalidRequest));
        errors["reason"].ShouldBe(("Reason is required.", CommerceErrorCodes.InvalidRequest));
        errors["expectedRevision"].ShouldBe(("The supplied value is invalid.", CommerceErrorCodes.InvalidRequest));
    }

    private static Task<string?> ReadMutationStateAsync(OrdersHarness harness, CustomerAccount account, CancellationToken ct)
    {
        const string query = "SELECT jsonb_build_array(" +
            """(SELECT jsonb_agg(b ORDER BY b."Id") FROM orders."Baskets" b WHERE b."TenantId" = $1), """ +
            """(SELECT jsonb_agg(o ORDER BY o."Id") FROM orders."Orders" o WHERE o."TenantId" = $1), """ +
            """(SELECT jsonb_agg(r ORDER BY r."Id") FROM orders."IdempotencyReceipts" r WHERE r."TenantId" = $1), """ +
            """(SELECT jsonb_agg(a ORDER BY a."Id") FROM orders."OrderAudit" a WHERE a."TenantId" = $1), """ +
            """(SELECT jsonb_agg(p ORDER BY p."Id") FROM orders."PlacementProbeWork" p WHERE p."TenantId" = $1))::text""";
        return Db.TextAsync(harness.Postgres.Orders.ConnectionString, query, ct, account.TenantId.ToString("D"));
    }

    private async Task AssertInvalidMutationAsync(CustomerAccount account, string endpoint, string body)
    {
        var ct = TestContext.Current.CancellationToken;
        var harness = fixture.Harness;
        using var http = harness.Http();
        var token = await harness.CustomerTokenAsync(account, ct).ConfigureAwait(true);
        var method = HttpMethod.Post;
        var path = "/v1/commerce/orders";
        var idempotencyKey = string.Empty;
        switch (endpoint)
        {
            case "basket":
                method = HttpMethod.Put;
                path = "/v1/commerce/basket";
                break;
            case "checkout":
                idempotencyKey = Guid.NewGuid().ToString("D");
                var basket = await OrdersFlow.PutBasketAsync(http, token, CommerceTestConfiguration.SharedOfferId, [], ct).ConfigureAwait(true);
                basket.Selected.ShouldBeTrue();
                break;
            case "decision":
            case "placement-evidence":
                var checkout = await OrdersFlow.CreatePayableOrderAsync(harness, http, token, CommerceTestConfiguration.SharedOfferId, [], ct).ConfigureAwait(true);

                // Binding queues the first payment check. Let it finish before comparing the
                // entire tenant, including this order's payment fence, across invalid requests.
                _ = await OrdersFlow.AwaitBoundProviderSessionAsync(harness, checkout.OrderId, ct).ConfigureAwait(true);
                await OrdersFlow.WaitForInitialVerificationToResettleAsync(harness, checkout.OrderId, ct).ConfigureAwait(true);
                path = OrdersFlow.AdminPath(account.TenantId, checkout.OrderId) + "/" + endpoint;
                token = await harness.AdminTokenAsync(harness.Keycloak.StaffFull, ct).ConfigureAwait(true);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(endpoint));
        }

        var before = await ReadMutationStateAsync(harness, account, ct).ConfigureAwait(true);
        using var request = new HttpRequestMessage(method, path) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        var accessToken = await token.IssueAsync(ct).ConfigureAwait(true);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        if (idempotencyKey.Length > 0)
        {
            request.Headers.Add("Idempotency-Key", idempotencyKey);
        }

        using var response = await http.Client.SendAsync(request, ct).ConfigureAwait(true);
        var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(true);
        (text.Contains(accessToken, StringComparison.Ordinal) || text.Contains(harness.Stripe.ApiKey, StringComparison.Ordinal)
            || text.Contains(harness.Stripe.WebhookSecret, StringComparison.Ordinal)
            || (idempotencyKey.Length > 0 && text.Contains(idempotencyKey, StringComparison.Ordinal)))
            .ShouldBeFalse("The validation response must not expose credentials or the checkout idempotency key.");
        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest, text);
        (response.Content.Headers.ContentType?.MediaType).ShouldBe("application/problem+json");
        using var problem = JsonDocument.Parse(text);
        problem.RootElement.GetProperty("status").GetInt32().ShouldBe(400);
        problem.RootElement.GetProperty("type").GetString().ShouldNotBeNullOrWhiteSpace();
        problem.RootElement.GetProperty("title").GetString().ShouldNotBeNullOrWhiteSpace();
        problem.RootElement.GetProperty("code").GetString().ShouldBe(CommerceErrorCodes.InvalidRequest);
        problem.RootElement.GetProperty("errors").GetArrayLength().ShouldBeGreaterThan(0);
        (await ReadMutationStateAsync(harness, account, ct).ConfigureAwait(true)).ShouldBe(before);
    }

    private async Task AssertBasketRejectedWithoutDispatchAsync(JsonObject body, string[] expectedNames)
    {
        var ct = TestContext.Current.CancellationToken;
        var harness = fixture.Harness;
        var account = harness.Keycloak.CustomerA;
        using var http = harness.Http();
        var token = await harness.CustomerTokenAsync(account, ct).ConfigureAwait(true);
        var before = await ReadMutationStateAsync(harness, account, ct).ConfigureAwait(true);
        var (response, work) = await harness.Store.ObserveAsync(
            scope => http.SendAsync(
                HttpMethod.Put,
                "/v1/commerce/basket",
                token,
                body,
                ct,
                new Dictionary<string, string>(StringComparer.Ordinal) { [OrdersStoreObserver.RequestHeader] = scope }),
            ct).ConfigureAwait(true);
        response.Status.ShouldBe(HttpStatusCode.BadRequest, response.Body);
        response.MediaType.ShouldBe("application/problem+json");
        response.Code().ShouldBe(CommerceErrorCodes.InvalidRequest, response.Body);
        using var problem = JsonDocument.Parse(response.Body);
        var errors = problem.RootElement.GetProperty("errors").EnumerateArray().ToArray();
        errors.Length.ShouldBe(expectedNames.Length, response.Body);
        errors.Select(error => error.GetProperty("name").GetString()).ShouldBe(expectedNames, ignoreOrder: true);
        errors.ShouldAllBe(error => string.Equals(error.GetProperty("code").GetString(), CommerceErrorCodes.InvalidRequest, StringComparison.Ordinal));
        work.Commands.ShouldBeEmpty();
        (await ReadMutationStateAsync(harness, account, ct).ConfigureAwait(true)).ShouldBe(before);
    }
}
