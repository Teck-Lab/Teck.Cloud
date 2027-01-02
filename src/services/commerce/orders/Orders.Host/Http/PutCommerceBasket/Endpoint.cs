using ErrorOr;
using FastEndpoints;
using Keycloak.AuthServices.Authorization;
using SharedKernel.Core.MultiTenancy;
using SharedKernel.Infrastructure.Hosting;
using SharedKernel.Infrastructure.Http;
using SharedKernel.Infrastructure.MultiTenancy;
using Teck.Cloud.Commerce.Contracts;
using Teck.Cloud.Commerce.Orders.Application.Baskets.Features.PutBasket.V1;
using Teck.Cloud.Commerce.Orders.Application.Orders.Responses;
using Teck.Cloud.Commerce.Orders.Host.Http.Common;
using Wolverine;

namespace Teck.Cloud.Commerce.Orders.Host.Http.PutCommerceBasket;

/// <summary>Replaces the authenticated subject's basket at an expected revision.</summary>
/// <param name="bus">The application message bus.</param>
/// <param name="operation">The established operation identity.</param>
public sealed class PutCommerceBasketEndpoint(IMessageBus bus, OperationContext operation) : Endpoint<PutCommerceBasketRequest, BasketDto>
{
    /// <inheritdoc/>
    public override void Configure()
    {
        RequestBinder(new RequestBinder<PutCommerceBasketRequest>(BindingSource.JsonBody));
        _ = Version(ServiceApi.V1);
        Put("/basket");
        Group<CustomerCommerceGroup>();
        Policies(CommerceAuth.CustomerPolicy);
        Options(builder => builder
            .ProducesProblem(400)
            .ProducesProblem(401)
            .ProducesProblem(403)
            .ProducesProblem(409)
            .ProducesProblem(422)
            .ProducesProblem(503)
            .RequireProtectedResource("basket", "update")
            .WithName("putCommerceBasket")
            .WithMetadata(OperationScope.Tenant)
            .WithMetadata(PublicOperationMetadata.Instance));
    }

    /// <inheritdoc/>
    public override async Task HandleAsync(PutCommerceBasketRequest req, CancellationToken ct)
    {
        var selection = req.Selection;
        var tenant = operation.Scope.TenantId!;
        var result = await bus.InvokeForTenantAsync<ErrorOr<BasketDto>>(
            tenant,
            new PutBasketCommand(
                tenant,
                operation.ActorId!,
                selection?.OfferId,
                selection?.AddOnCodes ?? [],
                req.ExpectedRevision!.Value),
            ct).ConfigureAwait(false);
        if (result.IsError)
        {
            _ = await Send.ResultAsync(OrderProblems.From(result.Errors)).ConfigureAwait(false);
            return;
        }

        _ = await Send.OkAsync(result.Value, ct).ConfigureAwait(false);
    }
}
