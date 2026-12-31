using ErrorOr;
using FastEndpoints;
using Keycloak.AuthServices.Authorization;
using SharedKernel.Core.MultiTenancy;
using SharedKernel.Infrastructure.Hosting;
using SharedKernel.Infrastructure.Http;
using SharedKernel.Infrastructure.MultiTenancy;
using Teck.Cloud.Commerce.Contracts;
using Teck.Cloud.Commerce.Orders.Application.Orders.Features.RecordPlacementEvidence.V1;
using Teck.Cloud.Commerce.Orders.Application.Orders.Responses;
using Teck.Cloud.Commerce.Orders.Host.Http.Common;
using Wolverine;

namespace Teck.Cloud.Commerce.Orders.Host.Http.RecordAdminPlacementEvidence;

/// <summary>Records placement evidence for one order in an administrative tenant.</summary>
/// <param name="bus">The application message bus.</param>
/// <param name="operation">The established operation identity.</param>
public sealed class RecordAdminPlacementEvidenceEndpoint(IMessageBus bus, OperationContext operation) : Endpoint<RecordAdminPlacementEvidenceRequest, AdminOrderResponse>
{
    /// <inheritdoc/>
    public override void Configure()
    {
        RequestBinder(new RequestBinder<RecordAdminPlacementEvidenceRequest>(BindingSource.JsonBody));
        _ = Version(ServiceApi.V1);
        Post("/{version}/admin/commerce/tenants/{tenantId}/orders/{orderId:guid}/placement-evidence");
        Policies(CommerceAuth.PlacementRecordPolicy);
        Options(builder => builder
            .ProducesProblem(400)
            .ProducesProblem(401)
            .ProducesProblem(403)
            .ProducesProblem(404)
            .ProducesProblem(409)
            .ProducesProblem(503)
            .RequireProtectedResource("placement-evidence", "record")
            .WithName("recordAdminPlacementEvidence")
            .WithMetadata(OperationScope.AdministrativeTenant("tenantId", CommerceAuth.PlacementRecordPolicy))
            .WithMetadata(new StaffGrantRequirement(CommerceAuth.PlacementRecordPermission, "tenantId", Operation: null))
            .WithMetadata(PublicOperationMetadata.Instance));
    }

    /// <inheritdoc/>
    public override async Task HandleAsync(RecordAdminPlacementEvidenceRequest req, CancellationToken ct)
    {
        var tenantId = Route<string>("tenantId")!;
        var orderId = Route<Guid>("orderId");
        var result = await bus.InvokeForTenantAsync<ErrorOr<AdminOrderDto>>(
            tenantId,
            new RecordPlacementEvidenceCommand(
                tenantId,
                orderId,
                req.PlacementId ?? string.Empty,
                req.EvidenceReference?.Trim() ?? string.Empty,
                req.ExpectedRevision,
                operation.ActorId!),
            ct).ConfigureAwait(false);
        if (result.IsError)
        {
            _ = await Send.ResultAsync(OrderProblems.From(result.Errors)).ConfigureAwait(false);
            return;
        }

        _ = await Send.OkAsync(AdminOrderMapper.ToResponse(result.Value), ct).ConfigureAwait(false);
    }
}
