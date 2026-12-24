using System.Text.Json;
using ErrorOr;
using FastEndpoints;
using Keycloak.AuthServices.Authorization;
using SharedKernel.Core.MultiTenancy;
using SharedKernel.Infrastructure.Hosting;
using SharedKernel.Infrastructure.MultiTenancy;
using Teck.Cloud.Commerce.Contracts;
using Teck.Cloud.Commerce.Orders.Application.Baskets.Features.PutBasket.V1;
using Teck.Cloud.Commerce.Orders.Application.Orders.Responses;
using Wolverine;

namespace Teck.Cloud.Commerce.Orders.Host.Http.PutCommerceBasket;

/// <summary>Replaces the authenticated subject's basket at an expected revision.</summary>
/// <param name="bus">The application message bus.</param>
/// <param name="operation">The established operation identity.</param>
public sealed class PutCommerceBasketEndpoint(IMessageBus bus, OperationContext operation) : EndpointWithoutRequest
{
    /// <inheritdoc/>
    public override void Configure()
    {
        _ = Version(ServiceApi.V1);
        Put("/{version}/commerce/basket");
        Policies(CommerceAuth.CustomerPolicy);
        Options(builder => builder
            .RequireProtectedResource("basket", "update")
            .WithName("putCommerceBasket").WithMetadata(OperationScope.Tenant));
    }

    /// <inheritdoc/>
    public override async Task HandleAsync(CancellationToken ct)
    {
        using var body = await CommerceMutationBody.ReadAsync(HttpContext.Request.Body, CommerceMutationBody.Shape.Basket, ct).ConfigureAwait(false);
        var root = body?.RootElement ?? default;
        var expectedRevision = CommerceMutationBody.ReadRevision(CommerceMutationBody.Member(root, "expectedRevision"));
        var selection = CommerceMutationBody.Member(root, "selection");
        var offerId = CommerceMutationBody.ReadString(CommerceMutationBody.Member(selection, "offerId"));
        var addOnCodes = CommerceMutationBody.ReadAddOns(CommerceMutationBody.Member(selection, "addOnCodes"));
        if (expectedRevision is null || (selection.ValueKind != JsonValueKind.Null && (string.IsNullOrWhiteSpace(offerId) || addOnCodes is null)))
        {
            _ = await Send.ResultAsync(CommerceHttpFailure.Result("invalid_request")).ConfigureAwait(false);
            return;
        }

        var tenant = operation.Scope.TenantId!;
        var result = await bus.InvokeForTenantAsync<ErrorOr<BasketDto>>(
            tenant,
            new PutBasketCommand(
                tenant,
                operation.ActorId!,
                offerId,
                addOnCodes ?? [],
                expectedRevision.Value),
            ct).ConfigureAwait(false);
        _ = await Send.ResultAsync(
            result.IsError
                ? CommerceHttpFailure.Result(result.FirstError.Code)
                : Results.Json(CommerceHttpViews.ToBasketView(result.Value), CommerceHttpViews.WebJson))
            .ConfigureAwait(false);
    }
}
