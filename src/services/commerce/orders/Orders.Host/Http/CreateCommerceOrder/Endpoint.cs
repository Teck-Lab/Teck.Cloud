using ErrorOr;
using FastEndpoints;
using Keycloak.AuthServices.Authorization;
using SharedKernel.Core.MultiTenancy;
using SharedKernel.Infrastructure.Hosting;
using SharedKernel.Infrastructure.Http;
using SharedKernel.Infrastructure.MultiTenancy;
using Teck.Cloud.Commerce.Contracts;
using Teck.Cloud.Commerce.Orders.Application.Orders.Entitlements;
using Teck.Cloud.Commerce.Orders.Application.Orders.Features.CreateOrder.V1;
using Teck.Cloud.Commerce.Orders.Application.Orders.Responses;
using Teck.Cloud.Commerce.Orders.Host.Http.Common;
using Teck.Cloud.Commerce.Orders.Host.Http.GetCommerceOrder;
using Wolverine;

namespace Teck.Cloud.Commerce.Orders.Host.Http.CreateCommerceOrder;

/// <summary>Creates or replays a checkout for the authenticated subject's basket revision.</summary>
/// <param name="bus">The application message bus.</param>
/// <param name="operation">The established operation identity.</param>
/// <param name="licenses">The confirmed customer license resolver.</param>
public sealed class CreateCommerceOrderEndpoint(
    IMessageBus bus,
    OperationContext operation,
    CommerceLicenseResolver licenses) : Endpoint<CreateCommerceOrderRequest, CheckoutResponse>
{
    /// <inheritdoc/>
    public override void Configure()
    {
        RequestBinder(new RequestBinder<CreateCommerceOrderRequest>(BindingSource.JsonBody | BindingSource.Headers));
        _ = Version(ServiceApi.V1);
        Post("/orders");
        Group<CustomerCommerceGroup>();
        Policies(CommerceAuth.CustomerPolicy);
        Options(builder => builder
            .ClearDefaultProduces()
            .Produces<CheckoutResponse>(StatusCodes.Status201Created)
            .ProducesProblem(400)
            .ProducesProblem(401)
            .ProducesProblem(403)
            .ProducesProblem(404)
            .ProducesProblem(409)
            .ProducesProblem(503)
            .RequireProtectedResource("orders", "create")
            .WithName("createCommerceOrder")
            .WithMetadata(OperationScope.Tenant)
            .WithMetadata(PublicOperationMetadata.Instance));
    }

    /// <inheritdoc/>
    public override async Task HandleAsync(CreateCommerceOrderRequest req, CancellationToken ct)
    {
        var tenant = operation.Scope.TenantId!;
        var result = await bus.InvokeForTenantAsync<ErrorOr<CheckoutResultDto>>(
            tenant,
            new CreateOrderCommand(tenant, operation.ActorId!, req.Body!.BasketRevision!.Value, req.IdempotencyKey),
            ct).ConfigureAwait(false);
        if (result.IsError)
        {
            _ = await Send.ResultAsync(OrderProblems.From(result.Errors)).ConfigureAwait(false);
            return;
        }

        var resolved = await licenses.ResolveAsync(result.Value.Order, ct).ConfigureAwait(false);
        if (resolved.IsError)
        {
            _ = await Send.ResultAsync(OrderProblems.From(resolved.Errors)).ConfigureAwait(false);
            return;
        }

        var response = new CheckoutResponse(CustomerOrderMapper.ToResponse(resolved.Value), result.Value.CheckoutUrl);
        _ = await Send.CreatedAtAsync(GetCommerceOrderEndpoint.RouteName, new { orderId = response.Order.OrderId }, response, cancellation: ct).ConfigureAwait(false);
    }
}
