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

    /// <summary>Admin forwards the complete combined Admin-decision validation list from Orders.</summary>
    /// <returns>The gateway decision-validation assertions.</returns>
    [Fact]
    public async Task AdminDecisionPreservesCombinedValidationDetails()
    {
        var ct = TestContext.Current.CancellationToken;
        var stack = await keycloak.StackAsync(ct).ConfigureAwait(true);
        var staff = await keycloak.StaffTokenAsync(keycloak.StaffFull, ct).ConfigureAwait(true);
        using var gateway = new CommerceHttp(stack.AdminGatewayAddress);
        var path = $"/v1/admin/commerce/tenants/{keycloak.TenantOneId:D}/orders/{Guid.NewGuid():D}/decision";
        var response = await gateway.PostAsync(
            path,
            staff,
            new JsonObject
            {
                ["decision"] = "maybe",
                ["reason"] = "   ",
                ["expectedRevision"] = 0,
            },
            ct).ConfigureAwait(true);

        response.Status.ShouldBe(HttpStatusCode.BadRequest, response.Body);
        response.MediaType.ShouldBe("application/problem+json");
        response.Code().ShouldBe(CommerceErrorCodes.InvalidRequest, response.Body);
        using var problem = JsonDocument.Parse(response.Body);
        var errors = problem.RootElement.GetProperty("errors").EnumerateArray().ToArray();
        errors.Length.ShouldBe(3);
        var names = errors.Select(error => error.GetProperty("name").GetString()).ToHashSet(StringComparer.Ordinal);
        names.SetEquals(["decision", "reason", "expectedRevision"]).ShouldBeTrue();
        errors.ShouldAllBe(error =>
            string.Equals(error.GetProperty("code").GetString(), CommerceErrorCodes.InvalidRequest, StringComparison.Ordinal)
            && !string.IsNullOrWhiteSpace(error.GetProperty("reason").GetString()));
    }
}
