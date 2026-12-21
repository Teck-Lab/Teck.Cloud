using ErrorOr;
using FastEndpoints;
using SharedKernel.Core.MultiTenancy;
using SharedKernel.Infrastructure.MultiTenancy;
using Teck.Cloud.Commerce.Contracts;
using Teck.Cloud.Commerce.Orders.Application.Baskets.Features.PutBasket.V1;
using Teck.Cloud.Commerce.Orders.Application.Orders.Responses;
using Wolverine;

namespace Teck.Cloud.Commerce.Orders.Host.Http;

/// <summary>Replaces the authenticated subject's basket at an expected revision.</summary>
/// <param name="bus">The application message bus.</param>
/// <param name="operation">The established operation identity.</param>
public sealed class PutCommerceBasketEndpoint(IMessageBus bus, OperationContext operation) : EndpointWithoutRequest
{
    /// <inheritdoc/>
    public override void Configure()
    {
        Put("/v1/commerce/basket");
        Policies(CommerceAuth.CustomerPolicy);
        Options(builder => builder.WithName("putCommerceBasket").WithMetadata(OperationScope.Tenant));
    }

    /// <inheritdoc/>
    public override async Task HandleAsync(CancellationToken ct)
    {
        var body = await CommerceMutationBody.ReadAsync(HttpContext.Request.Body, ct).ConfigureAwait(false);
        var expectedRevision = CommerceMutationBody.ReadRevision(body?["expectedRevision"]);
        var selection = body?["selection"];
        var offer = selection as System.Text.Json.Nodes.JsonObject;
        var offerId = CommerceMutationBody.ReadString(offer?["offerId"]);
        var addOnCodes = CommerceMutationBody.ReadAddOns(offer?["addOnCodes"]);
        if (expectedRevision is null || !body!.ContainsKey("selection") ||
            (selection is not null && (string.IsNullOrWhiteSpace(offerId) || addOnCodes is null)))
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
