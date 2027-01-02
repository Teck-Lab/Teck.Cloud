using ErrorOr;
using FastEndpoints;
using Keycloak.AuthServices.Authorization;
using SharedKernel.Infrastructure.Hosting;
using SharedKernel.Infrastructure.Http;
using SharedKernel.Infrastructure.MultiTenancy;
using Teck.Cloud.Commerce.Contracts;
using Teck.Cloud.Commerce.Orders.Application.Orders.Discovery;
using Teck.Cloud.Commerce.Orders.Application.Orders.Features.GetAdminWorkspace.V1;
using Teck.Cloud.Commerce.Orders.Host.Http.Common;

namespace Teck.Cloud.Commerce.Orders.Host.Http.GetAdminCommerceWorkspace;

/// <summary>Returns one authorized organization workspace with at most ten recent order summaries.</summary>
/// <param name="workspace">The organization workspace service.</param>
public sealed class GetAdminCommerceWorkspaceEndpoint(GetAdminWorkspaceService workspace)
    : Endpoint<EmptyRequest, WorkspaceResponse>
{
    /// <inheritdoc/>
    public override void Configure()
    {
        _ = Version(ServiceApi.V1);
        Get("/tenants/{tenantId}/workspace");
        Group<AdminCommerceGroup>();
        Policies(CommerceAuth.OrdersReadPolicy);
        Options(builder => builder
            .ProducesProblem(400)
            .ProducesProblem(401)
            .ProducesProblem(403)
            .ProducesProblem(503)
            .RequireProtectedResource("admin-orders", "read")
            .WithName("getAdminCommerceWorkspace")
            .WithMetadata(OperationScope.AdministrativeTenant(
                "tenantId",
                CommerceAuth.OrdersReadPolicy,
                StaffDiscoveryLimits.Deadline))
            .WithMetadata(PublicOperationMetadata.Instance));
    }

    /// <inheritdoc/>
    public override async Task HandleAsync(EmptyRequest req, CancellationToken ct)
    {
        var raw = Route<string>("tenantId");
        if (string.IsNullOrWhiteSpace(raw) || !Guid.TryParseExact(raw, "D", out var parsed)
            || !string.Equals(parsed.ToString("D"), raw, StringComparison.Ordinal))
        {
            _ = await Send.ResultAsync(OrderProblems.From([
                Error.Validation("invalid_request", "The tenant id must be a canonical lowercase UUID."),
            ])).ConfigureAwait(false);
            return;
        }

        var result = await workspace.ExecuteAsync(parsed.ToString("D"), ct).ConfigureAwait(false);
        if (result.IsError)
        {
            _ = await Send.ResultAsync(OrderProblems.From(result.Errors)).ConfigureAwait(false);
            return;
        }

        _ = await Send.OkAsync(StaffWorkspaceResponseProjection.ToResponse(result.Value), ct).ConfigureAwait(false);
    }
}
