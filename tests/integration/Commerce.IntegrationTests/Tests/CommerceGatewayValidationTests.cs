using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Commerce.IntegrationTests.Infrastructure;
using Shouldly;
using Teck.Cloud.Commerce.Contracts;
using Xunit;

namespace Commerce.IntegrationTests.Tests;

/// <summary>Exercises the public validation contract across each real gateway and Orders.</summary>
/// <param name="keycloak">The shared disposable identity provider.</param>
[Collection(CommerceIntegrationSuite.Name)]
public sealed class CommerceGatewayValidationTests(CommerceKeycloakFixture keycloak)
{
    /// <summary>Both callers receive the Orders validator's field error on an out-of-range limit.</summary>
    /// <param name="admin">Whether to use the staff route.</param>
    /// <returns>The public response assertions.</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OrderListPreservesValidationDetails(bool admin)
    {
        var ct = TestContext.Current.CancellationToken;
        var stack = await keycloak.StackAsync(ct).ConfigureAwait(true);
        var token = admin
            ? await keycloak.StaffTokenAsync(keycloak.StaffFull, ct).ConfigureAwait(true)
            : (await keycloak.CustomerTokenAsync(keycloak.CustomerA, ct).ConfigureAwait(true)).AccessToken;
        using var gateway = new CommerceHttp(admin ? stack.AdminGatewayAddress : stack.CustomerGatewayAddress);
        var path = admin
            ? $"/v1/admin/commerce/tenants/{keycloak.TenantOneId:D}/orders"
            : "/v1/commerce/orders";

        var response = await gateway.GetAsync(path + "?limit=101", token, ct).ConfigureAwait(true);

        response.Status.ShouldBe(HttpStatusCode.BadRequest, response.Body);
        response.Code().ShouldBe(CommerceErrorCodes.InvalidRequest, response.Body);
        var error = response.Json()["errors"]!.AsArray().ShouldHaveSingleItem()!;
        string.Equals(error["name"]!.GetValue<string>(), "limit", StringComparison.OrdinalIgnoreCase).ShouldBeTrue();
        error["reason"]!.GetValue<string>().ShouldNotBeNullOrWhiteSpace();
        error["code"]!.GetValue<string>().ShouldNotBeNullOrWhiteSpace();
    }

    /// <summary>Direct Orders and Admin gateway preserve exact combined diagnostics, admit a control, deny an invalid request and leave the seeded order and audit unchanged.</summary>
    /// <returns>The gateway decision-validation assertions.</returns>
#pragma warning disable MA0051 // The direct, proxied, denied and admitted checks share one seeded order and access witness.
    [Fact]
    public async Task AdminDecisionPreservesCombinedValidationDetails()
    {
        var ct = TestContext.Current.CancellationToken;
        var stack = await keycloak.StackAsync(ct).ConfigureAwait(true);
        var staff = await keycloak.StaffTokenAsync(keycloak.StaffFull, ct).ConfigureAwait(true);
        var readOnly = await keycloak.StaffTokenAsync(keycloak.StaffReadOnly, ct).ConfigureAwait(true);
        var customerToken = (await keycloak.CustomerTokenAsync(keycloak.CustomerA, ct).ConfigureAwait(true)).AccessToken;
        using var customer = new CommerceHttp(stack.CustomerGatewayAddress);
        var checkout = await CommerceFlow.CreatePayableOrderAsync(
            stack,
            customer,
            customerToken,
            CommerceTestConfiguration.SharedOfferId,
            [],
            ct).ConfigureAwait(true);
        stack.Stripe.MarkPaid(checkout.OrderId, stack.Stripe.Now.AddMonths(1));
        var paidEvent = "evt_validation_" + checkout.OrderId.ToString("N");
        await CommerceFlow.WebhookAsync(stack, paidEvent, "checkout.session.completed", checkout.OrderId, "checkout.session", ct).ConfigureAwait(true);
        await CommerceFlow.WaitReceiptCompletedAsync(stack, paidEvent, ct).ConfigureAwait(true);
        await CommerceFlow.WaitPaymentAsync(stack, checkout.OrderId, ct).ConfigureAwait(true);
        var tenant = keycloak.TenantOneId;
        var path = $"/v1/admin/commerce/tenants/{tenant:D}/orders/{checkout.OrderId:D}/decision";
        var staffOrders = await CommerceFlow.AdminOrdersTokenAsync(keycloak, staff, ct).ConfigureAwait(true);
        var invalidBody = new JsonObject
        {
            ["decision"] = "maybe",
            ["reason"] = "   ",
            ["expectedRevision"] = 0,
        };
        using var orders = new CommerceHttp(stack.OrdersHttpAddress);
        using var admin = new CommerceHttp(stack.AdminGatewayAddress);
        var before = await ReadOrderAuditSnapshotAsync(stack, checkout.OrderId, ct).ConfigureAwait(true);

        var directReads = stack.OrdersStoreReads.Sequence;
        var direct = await orders.PostAsync(path, staffOrders, invalidBody, ct).ConfigureAwait(true);
        AssertCombinedDecisionProblem(direct, "direct Orders decision validation");
        stack.OrdersStoreReads.CorrelatedReads(directReads, checkout.OrderId, CommerceStoreReadObserver.OrdersTable).ShouldBeEmpty();

        var proxiedReads = stack.OrdersStoreReads.Sequence;
        var proxied = await admin.PostAsync(path, staff, invalidBody, ct).ConfigureAwait(true);
        AssertCombinedDecisionProblem(proxied, "Admin gateway decision validation");
        stack.OrdersStoreReads.CorrelatedReads(proxiedReads, checkout.OrderId, CommerceStoreReadObserver.OrdersTable).ShouldBeEmpty();
        AssertSameValidationProblem(direct, proxied);

        var deniedReads = stack.OrdersStoreReads.Sequence;
        var denied = await admin.PostAsync(path, readOnly, invalidBody, ct).ConfigureAwait(true);
        denied.Status.ShouldBe(HttpStatusCode.Forbidden, denied.Body);
        denied.Code().ShouldBe(CommerceErrorCodes.Forbidden, denied.Body);
        stack.OrdersStoreReads.CorrelatedReads(deniedReads, checkout.OrderId, CommerceStoreReadObserver.OrdersTable).ShouldBeEmpty();
        (await ReadOrderAuditSnapshotAsync(stack, checkout.OrderId, ct).ConfigureAwait(true)).ShouldBe(before);

        var revision = checked((uint)await Db.ScalarAsync(
            stack.Postgres.Orders.ConnectionString,
            """SELECT "Revision" FROM orders."Orders" WHERE "Id" = $1""",
            ct,
            checkout.OrderId).ConfigureAwait(true));
        var admittedReads = stack.OrdersStoreReads.Sequence;
        var admitted = await admin.PostAsync(
            path,
            staff,
            new JsonObject
            {
                ["decision"] = "approve",
                ["reason"] = "gateway-admitted-control",
                ["expectedRevision"] = revision,
            },
            ct).ConfigureAwait(true);
        admitted.Status.ShouldBe(HttpStatusCode.OK, admitted.Body);
        stack.OrdersStoreReads.CorrelatedReads(admittedReads, checkout.OrderId, CommerceStoreReadObserver.OrdersTable).ShouldNotBeEmpty();
        var snapshotAfter = await ReadOrderAuditSnapshotAsync(stack, checkout.OrderId, ct).ConfigureAwait(true);
        string.Equals(snapshotAfter, before, StringComparison.Ordinal).ShouldBeFalse();
        var audit = await Db.TextAsync(
            stack.Postgres.Orders.ConnectionString,
            """SELECT "Reason" FROM orders."OrderAudit" WHERE "OrderId" = $1 AND "Action" = 1""",
            ct,
            checkout.OrderId).ConfigureAwait(true);
        audit.ShouldBe("gateway-admitted-control");
    }
#pragma warning restore MA0051

    private static void AssertSameValidationProblem(ApiResponse direct, ApiResponse proxied)
    {
        var directProblem = JsonNode.Parse(direct.Body).ShouldNotBeNull().AsObject();
        var proxiedProblem = JsonNode.Parse(proxied.Body).ShouldNotBeNull().AsObject();
        var directTraceId = directProblem["traceId"]?.GetValue<string>();
        var proxiedTraceId = proxiedProblem["traceId"]?.GetValue<string>();
        if (directTraceId is not null || proxiedTraceId is not null)
        {
            directTraceId.ShouldNotBeNullOrWhiteSpace("Direct decision validation trace id");
            proxiedTraceId.ShouldNotBeNullOrWhiteSpace("Proxied decision validation trace id");
            string.Equals(directTraceId, proxiedTraceId, StringComparison.Ordinal).ShouldBeFalse(
                "Direct and proxied decision validation responses must retain independent trace ids.");
            _ = directProblem.Remove("traceId");
            _ = proxiedProblem.Remove("traceId");
        }

        JsonNode.DeepEquals(directProblem, proxiedProblem).ShouldBeTrue(
            "Direct and proxied decision validation must preserve the same public fields: direct=" + direct.Body + " proxied=" + proxied.Body);
    }

    private static void AssertCombinedDecisionProblem(ApiResponse response, string because)
    {
        response.Status.ShouldBe(HttpStatusCode.BadRequest, because + " " + response.Body);
        response.MediaType.ShouldBe("application/problem+json", because);
        response.Code().ShouldBe(CommerceErrorCodes.InvalidRequest, because + " " + response.Body);
        using var problem = JsonDocument.Parse(response.Body);
        problem.RootElement.GetProperty("status").GetInt32().ShouldBe(400, because);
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

    private static Task<string?> ReadOrderAuditSnapshotAsync(CommerceStack stack, Guid orderId, CancellationToken cancellationToken) =>
        Db.TextAsync(
            stack.Postgres.Orders.ConnectionString,
            """SELECT jsonb_build_object('order', to_jsonb(o), 'audit', COALESCE((SELECT jsonb_agg(a ORDER BY a."Id") FROM orders."OrderAudit" a WHERE a."OrderId" = o."Id"), '[]'::jsonb))::text FROM orders."Orders" o WHERE o."Id" = $1""",
            cancellationToken,
            orderId);
}
