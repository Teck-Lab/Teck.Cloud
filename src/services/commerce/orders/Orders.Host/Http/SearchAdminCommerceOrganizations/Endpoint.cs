using FastEndpoints;
using Keycloak.AuthServices.Authorization;
using SharedKernel.Infrastructure.Hosting;
using SharedKernel.Infrastructure.MultiTenancy;
using Teck.Cloud.Commerce.Contracts;
using Teck.Cloud.Commerce.Orders.Application.Orders.Features.SearchAdminOrganizations.V1;
using Teck.Cloud.Commerce.Orders.Host.Http.Common;

namespace Teck.Cloud.Commerce.Orders.Host.Http.SearchAdminCommerceOrganizations;

/// <summary>Searches active customer organizations explicitly assigned to the staff principal.</summary>
/// <param name="search">The bounded discovery service.</param>
public sealed class SearchAdminCommerceOrganizationsEndpoint(SearchAdminOrganizationsService search)
    : Endpoint<SearchOrganizationsRequest, OrganizationPageResponse>
{
    /// <inheritdoc/>
    public override void Configure()
    {
        RequestBinder(new RequestBinder<SearchOrganizationsRequest>(BindingSource.QueryParams));
        _ = Version(ServiceApi.V1);
        Get("/{version}/admin/commerce/organizations");
        Policies(CommerceAuth.OrdersReadPolicy);
        Options(builder => builder
            .ProducesProblem(400)
            .ProducesProblem(401)
            .ProducesProblem(403)
            .ProducesProblem(503)
            .RequireProtectedResource("admin-orders", "read")
            .WithName("searchAdminCommerceOrganizations")
            .WithMetadata(OperationScope.Global)
            .WithMetadata(new StaffGrantRequirement(CommerceAuth.OrdersReadPermission, RouteTenantParameter: null, Operation: "searchAdminCommerceOrganizations")));
    }

    /// <inheritdoc/>
    public override async Task HandleAsync(SearchOrganizationsRequest req, CancellationToken ct)
    {
        var scope = StaffGrantRequestContext.Require(HttpContext);
        var result = await search.ExecuteAsync(scope, req.Name!, req.Limit ?? 25, req.Cursor, ct).ConfigureAwait(false);
        if (result.IsError)
        {
            _ = await Send.ResultAsync(OrderProblems.From(result.Errors)).ConfigureAwait(false);
            return;
        }

        _ = await Send.OkAsync(StaffWorkspaceResponseProjection.ToResponse(result.Value), ct).ConfigureAwait(false);
    }
}
