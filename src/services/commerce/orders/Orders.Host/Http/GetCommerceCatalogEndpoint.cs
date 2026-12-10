using ErrorOr;
using FastEndpoints;
using SharedKernel.Core.MultiTenancy;
using SharedKernel.Infrastructure.MultiTenancy;
using Teck.Cloud.Commerce.Contracts;
using Teck.Cloud.Commerce.Orders.Application.Catalog.Features.GetCatalog.V1;
using Teck.Cloud.Commerce.Orders.Application.Orders.Responses;
using Wolverine;

namespace Teck.Cloud.Commerce.Orders.Host.Http;

/// <summary>Returns the authenticated tenant's commerce catalog.</summary>
/// <param name="bus">The application message bus.</param>
/// <param name="operation">The established operation identity.</param>
public sealed class GetCommerceCatalogEndpoint(IMessageBus bus, OperationContext operation) : EndpointWithoutRequest
{
    /// <inheritdoc/>
    public override void Configure()
    {
        Get("/v1/commerce/catalog");
        Policies(CommerceAuth.CustomerPolicy);
        Options(builder => builder.WithName("getCommerceCatalog").WithMetadata(OperationScope.Tenant));
    }

    /// <inheritdoc/>
    public override async Task HandleAsync(CancellationToken ct)
    {
        var tenant = operation.Scope.TenantId!;
        var result = await bus.InvokeForTenantAsync<ErrorOr<IReadOnlyList<OfferDto>>>(
            tenant,
            new GetCatalogQuery(tenant),
            ct).ConfigureAwait(false);
        _ = await Send.ResultAsync(
            result.IsError
                ? CommerceHttpFailure.Result(result.FirstError.Code)
                : Results.Json(new { offers = result.Value.Select(CommerceHttpViews.ToOfferView) }, CommerceHttpViews.WebJson))
            .ConfigureAwait(false);
    }
}
