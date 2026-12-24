using ErrorOr;
using FastEndpoints;
using Keycloak.AuthServices.Authorization;
using SharedKernel.Core.MultiTenancy;
using SharedKernel.Infrastructure.Hosting;
using SharedKernel.Infrastructure.MultiTenancy;
using Teck.Cloud.Commerce.Contracts;
using Teck.Cloud.Commerce.Orders.Application.Orders.Features.RecordPlacementEvidence.V1;
using Teck.Cloud.Commerce.Orders.Application.Orders.Responses;
using Wolverine;

namespace Teck.Cloud.Commerce.Orders.Host.Http.RecordAdminPlacementEvidence;

/// <summary>Records placement evidence for one order in an administrative tenant.</summary>
/// <param name="bus">The application message bus.</param>
/// <param name="operation">The established operation identity.</param>
public sealed class RecordAdminPlacementEvidenceEndpoint(IMessageBus bus, OperationContext operation) : EndpointWithoutRequest
{
    /// <inheritdoc/>
    public override void Configure()
    {
        _ = Version(ServiceApi.V1);
        Post("/{version}/admin/commerce/tenants/{tenantId}/orders/{orderId:guid}/placement-evidence");
        Policies(CommerceAuth.PlacementRecordPolicy);
        Options(builder => builder
            .RequireProtectedResource("placement-evidence", "record")
            .WithName("recordAdminPlacementEvidence")
            .WithMetadata(OperationScope.AdministrativeTenant("tenantId", CommerceAuth.PlacementRecordPolicy)));
    }

    /// <inheritdoc/>
    public override async Task HandleAsync(CancellationToken ct)
    {
        var tenantId = Route<string>("tenantId")!;
        var orderId = Route<Guid>("orderId");
        using var body = await CommerceMutationBody.ReadAsync(HttpContext.Request.Body, CommerceMutationBody.Shape.PlacementEvidence, ct).ConfigureAwait(false);
        var root = body?.RootElement ?? default;
        var placementId = CommerceMutationBody.ReadString(CommerceMutationBody.Member(root, "placementId"));
        var reference = CommerceMutationBody.ReadString(CommerceMutationBody.Member(root, "evidenceReference"))?.Trim();
        var revision = CommerceMutationBody.ReadRevision(CommerceMutationBody.Member(root, "expectedRevision"));
        if (!Guid.TryParse(placementId, out _) ||
            string.IsNullOrWhiteSpace(reference) || reference.Length > 512 || revision is not > 0)
        {
            _ = await Send.ResultAsync(CommerceHttpFailure.Result("invalid_request")).ConfigureAwait(false);
            return;
        }

        var result = await bus.InvokeForTenantAsync<ErrorOr<AdminOrderDto>>(
            tenantId,
            new RecordPlacementEvidenceCommand(
                tenantId,
                orderId,
                placementId ?? string.Empty,
                reference,
                revision.Value,
                operation.ActorId!),
            ct).ConfigureAwait(false);
        _ = await Send.ResultAsync(
            result.IsError
                ? CommerceHttpFailure.Result(result.FirstError.Code)
                : Results.Json(CommerceAdminViews.ToAdminView(result.Value), CommerceHttpViews.WebJson))
            .ConfigureAwait(false);
    }
}
