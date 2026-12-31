using System.Net;
using System.Text.Json;
using Shouldly;
using Teck.Cloud.Commerce.Contracts;

namespace AdminGateway.IntegrationTests;

/// <summary>Concrete requests and authorization expectations for the nine documented Admin operations.</summary>
internal static class AdminStaffRoutes
{
    internal const string OrdersTemplate = "/v1/admin/commerce/tenants/{tenantId}/orders";
    internal const string DetailTemplate = OrdersTemplate + "/{orderId}";
    internal const string CatalogTemplate = "/v1/admin/commerce/tenants/{tenantId}/catalog";
    internal const string ListQuery = "?limit=17&cursor=two%2Bparts%2Fnext";
    internal const string OrganizationsTemplate = "/v1/admin/commerce/organizations";
    internal const string OrderLookupTemplate = "/v1/admin/commerce/order-lookup/{orderId}";
    internal const string WorkspaceTemplate = "/v1/admin/commerce/tenants/{tenantId}/workspace";
    internal const string WorkQueueTemplate = "/v1/admin/commerce/order-work-queue";
    internal const string SearchQuery = "?name=Commerce&limit=17";
    internal const string WorkQueueQuery = "?status=paid_not_ready&limit=17";
    internal const string ForbiddenProblem = """
        {"type":"about:blank","title":"Forbidden","status":403,"code":"forbidden"}
        """;

    internal static IReadOnlyList<StaffRoute> All { get; } =
    [
        new("listAdminCommerceOrders", HttpMethod.Get, OrdersTemplate, CommerceAuth.OrdersReadPolicy, CommerceAuth.OrdersReadPermission, Query: ListQuery),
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
        new("searchAdminCommerceOrganizations", HttpMethod.Get, OrganizationsTemplate, CommerceAuth.OrdersReadPolicy, CommerceAuth.OrdersReadPermission, Query: SearchQuery),
        new("resolveAdminCommerceOrder", HttpMethod.Get, OrderLookupTemplate, CommerceAuth.OrdersReadPolicy, CommerceAuth.OrdersReadPermission),
        new("getAdminCommerceWorkspace", HttpMethod.Get, WorkspaceTemplate, CommerceAuth.OrdersReadPolicy, CommerceAuth.OrdersReadPermission),
        new("listAdminCommerceOrderWorkQueue", HttpMethod.Get, WorkQueueTemplate, CommerceAuth.OrdersReadPolicy, CommerceAuth.OrdersReadPermission, Query: WorkQueueQuery),
<<:open /home/agent/multica_workspaces/teck-cloud-53edd68071c8/teccl-75-74951fcc5880/workdir/Teck.Cloud/tests/integration/AdminGateway.IntegrationTests/AdminStaffEdgeTests.cs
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

    internal sealed record StaffRoute(string Id, HttpMethod Method, string Template, string Policy, string Permission, string? Body = null, string? Query = null)
    {
        internal string Path(Guid tenant, Guid order) => Expand(Template, tenant, order);

        internal string Target(Guid tenant, Guid order) => Query is null ? Path(tenant, order) : Path(tenant, order) + Query;

        internal string InvalidSyntaxTarget() => Id switch
        {
            "searchAdminCommerceOrganizations" => OrganizationsTemplate + "?name=a",
            "resolveAdminCommerceOrder" => "/v1/admin/commerce/order-lookup/not-a-uuid",
            "getAdminCommerceWorkspace" => "/v1/admin/commerce/tenants/not-a-uuid/workspace",
            "listAdminCommerceOrderWorkQueue" => WorkQueueTemplate + "?limit=0",
            _ => Expand(Template, "not-a-uuid", Guid.NewGuid()),
        };
    }
}
