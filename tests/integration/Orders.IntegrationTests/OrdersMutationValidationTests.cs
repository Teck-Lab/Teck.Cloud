using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Shouldly;
using Teck.Cloud.Commerce.Contracts;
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
    [InlineData("basket", """{"expectedRevision":0,"selection":null,"Selection":null}""")]
    [InlineData("checkout", """{"basketRevision":1,"currency":"USD"}""")]
    [InlineData("decision", """{"decision":"approve","reason":"review","expectedRevision":1,"actorId":"other"}""")]
    [InlineData("placement-evidence", """{"placementId":"22222222-2222-4222-8222-222222222222","evidenceReference":"verified","expectedRevision":1,"extra":null}""")]
    public Task InvalidCommerceMutationBodiesAreRejectedBeforeDispatch(string endpoint, string body) =>
        AssertInvalidMutationAsync(
            string.Equals(endpoint, "checkout", StringComparison.Ordinal) ? fixture.Harness.Keycloak.CustomerB : fixture.Harness.Keycloak.CustomerA,
            endpoint,
            body);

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
        (await ReadMutationStateAsync(harness, account, ct).ConfigureAwait(true)).ShouldBe(before);
    }
}
