using System.Net;
using System.Text.Json;
using Shouldly;
using Teck.Cloud.Commerce.Contracts;

namespace AdminGateway.IntegrationTests;

/// <summary>Concrete requests and authorization expectations for the five documented Admin operations.</summary>
internal static class AdminStaffRoutes
{
    internal const string OrdersTemplate = "/v1/admin/commerce/tenants/{tenantId}/orders";
    internal const string DetailTemplate = OrdersTemplate + "/{orderId}";
    internal const string CatalogTemplate = "/v1/admin/commerce/tenants/{tenantId}/catalog";
    internal const string ListQuery = "?limit=17&cursor=two%2Bparts%2Fnext";
    internal const string ForbiddenProblem = """
        {"type":"about:blank","title":"Forbidden","status":403,"code":"forbidden"}
        """;

    internal static IReadOnlyList<StaffRoute> All { get; } =
    [
        new("listAdminCommerceOrders", HttpMethod.Get, OrdersTemplate, CommerceAuth.OrdersReadPolicy, CommerceAuth.OrdersReadPermission),
        new("getAdminCommerceOrder", HttpMethod.Get, DetailTemplate, CommerceAuth.OrdersReadPolicy, CommerceAuth.OrdersReadPermission),
        new(
            "decideAdminCommerceOrder",
            HttpMethod.Post,
            DetailTemplate + "/decision",
            CommerceAuth.OrdersDecidePolicy,
            CommerceAuth.OrdersDecidePermission,
            "{ \"decision\": \"approve\", \"reason\": \"r\u00e9vision termin\u00e9e\", \"expectedRevision\": 2 }\n"),
        new(
            "recordAdminPlacementEvidence",
            HttpMethod.Post,
            DetailTemplate + "/placement-evidence",
            CommerceAuth.PlacementRecordPolicy,
            CommerceAuth.PlacementRecordPermission,
            "{\n  \"placementId\": \"11111111-1111-4111-8111-111111111111\", \"evidenceReference\": \"evidence-1\", \"expectedRevision\": 2\n}"),
        new("getAdminCommerceCatalog", HttpMethod.Get, CatalogTemplate, CommerceAuth.OrdersReadPolicy, CommerceAuth.OrdersReadPermission),
    ];

    internal static string Expand(string template, Guid tenant, Guid order) => Expand(template, tenant.ToString("D"), order);

    internal static string Expand(string template, string tenant, Guid order) => template
        .Replace("{tenantId}", tenant, StringComparison.Ordinal)
        .Replace("{orderId}", order.ToString("D"), StringComparison.Ordinal);

    internal static async Task AssertProblemAsync(HttpResponseMessage response, HttpStatusCode status, string code, CancellationToken cancellationToken)
    {
        response.StatusCode.ShouldBe(status);
        response.Content.Headers.ContentType?.MediaType.ShouldBe("application/problem+json");
        using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
        problem.RootElement.GetProperty("code").GetString().ShouldBe(code);
    }

    internal sealed record StaffRoute(string Id, HttpMethod Method, string Template, string Policy, string Permission, string? Body = null)
    {
        internal string Path(Guid tenant, Guid order) => Expand(Template, tenant, order);

        internal string Target(Guid tenant, Guid order) => Body is null && string.Equals(Template, OrdersTemplate, StringComparison.Ordinal)
            ? Path(tenant, order) + ListQuery
            : Path(tenant, order);
    }
}
