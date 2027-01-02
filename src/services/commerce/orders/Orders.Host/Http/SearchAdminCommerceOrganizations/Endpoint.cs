using ErrorOr;
using FastEndpoints;
using Keycloak.AuthServices.Authorization;
using SharedKernel.Infrastructure.Hosting;
using SharedKernel.Infrastructure.Http;
using SharedKernel.Infrastructure.MultiTenancy;
using Teck.Cloud.Commerce.Contracts;
using Teck.Cloud.Commerce.Orders.Application.Orders.Features.SearchAdminOrganizations.V1;
using Teck.Cloud.Commerce.Orders.Application.Orders.Ports;
using Teck.Cloud.Commerce.Orders.Application.Orders.Responses;
using Teck.Cloud.Commerce.Orders.Host.Http.Common;
using Wolverine;

namespace Teck.Cloud.Commerce.Orders.Host.Http.SearchAdminCommerceOrganizations;

/// <summary>Searches active customer organizations.</summary>
/// <param name="bus">The application message bus.</param>
public sealed class SearchAdminCommerceOrganizationsEndpoint(IMessageBus bus)
    : Endpoint<SearchOrganizationsRequest, OrganizationPageResponse>
{
    /// <inheritdoc/>
    public override void Configure()
    {
        RequestBinder(new RequestBinder<SearchOrganizationsRequest>(BindingSource.QueryParams));
        _ = Version(ServiceApi.V1);
        Get("/organizations");
        Group<AdminCommerceGroup>();
        Policies(CommerceAuth.OrdersReadPolicy);
        Options(builder => builder
            .ProducesProblem(400)
            .ProducesProblem(401)
            .ProducesProblem(403)
            .ProducesProblem(503)
            .RequireProtectedResource("admin-orders", "read")
            .WithName("searchAdminCommerceOrganizations")
            .WithMetadata(OperationScope.Global)
            .WithMetadata(PublicOperationMetadata.Instance));
    }

    /// <inheritdoc/>
    public override async Task HandleAsync(SearchOrganizationsRequest req, CancellationToken ct)
    {
        var issuer = User.FindFirst("iss")?.Value;
        var subject = User.FindFirst("sub")?.Value;
        if (string.IsNullOrWhiteSpace(issuer) || string.IsNullOrWhiteSpace(subject))
        {
            _ = await Send.ForbiddenAsync(ct).ConfigureAwait(false);
            return;
        }

        var scope = new StaffCursorIdentity(issuer, subject);
        var result = await bus.InvokeAsync<ErrorOr<OrganizationPageDto>>(
            new SearchAdminOrganizationsQuery(scope, req.Name, req.Limit, req.Cursor),
            ct).ConfigureAwait(false);
        if (result.IsError)
        {
            _ = await Send.ResultAsync(OrderProblems.From(result.Errors)).ConfigureAwait(false);
            return;
        }

        _ = await Send.OkAsync(StaffWorkspaceResponseProjection.ToResponse(result.Value), ct).ConfigureAwait(false);
    }
}
