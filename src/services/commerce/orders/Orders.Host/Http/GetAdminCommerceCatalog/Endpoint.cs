using ErrorOr;
using FastEndpoints;
using Keycloak.AuthServices.Authorization;
using SharedKernel.Core.MultiTenancy;
using SharedKernel.Infrastructure.Hosting;
using SharedKernel.Infrastructure.MultiTenancy;
using Teck.Cloud.Commerce.Contracts;
using Teck.Cloud.Commerce.Orders.Application.Catalog.Features.GetCatalog.V1;
using Teck.Cloud.Commerce.Orders.Application.Orders.Responses;
using Teck.Cloud.Commerce.Orders.Host.Http.Common;
using Wolverine;

namespace Teck.Cloud.Commerce.Orders.Host.Http.GetAdminCommerceCatalog;

/// <summary>Returns the selected tenant's commerce catalog for staff review.</summary>
/// <param name="bus">The application message bus.</param>
/// <param name="operation">The established operation identity.</param>
public sealed class GetAdminCommerceCatalogEndpoint(IMessageBus bus, OperationContext operation) : EndpointWithoutRequest<CatalogResponse>
{
    private const int MaximumOffers = 20;
    private const int MaximumAddOnsPerOffer = 20;

    /// <inheritdoc/>
    public override void Configure()
    {
        _ = Version(ServiceApi.V1);
        Get("/{version}/admin/commerce/tenants/{tenantId}/catalog");
        Policies(CommerceAuth.OrdersReadPolicy);
        Options(builder => builder
            .ProducesProblem(400)
            .ProducesProblem(401)
            .ProducesProblem(403)
            .ProducesProblem(503)
            .RequireProtectedResource("admin-orders", "read")
            .WithName("getAdminCommerceCatalog")
            .WithMetadata(OperationScope.AdministrativeTenant("tenantId", CommerceAuth.OrdersReadPolicy)));
    }

    /// <inheritdoc/>
    public override async Task HandleAsync(CancellationToken ct)
    {
        var tenantId = operation.Scope.TenantId!;
        var result = await bus.InvokeForTenantAsync<ErrorOr<IReadOnlyList<OfferDto>>>(
            tenantId,
            new GetCatalogQuery(tenantId),
            ct).ConfigureAwait(false);
        if (result.IsError)
        {
            _ = await Send.ResultAsync(OrderProblems.From(result.Errors)).ConfigureAwait(false);
            return;
        }

        if (!IsRepresentable(result.Value))
        {
            _ = await Send.ResultAsync(OrderProblems.DependencyUnavailable()).ConfigureAwait(false);
            return;
        }

        _ = await Send.OkAsync(new CatalogResponse(result.Value.Select(CatalogOfferMapper.ToResponse)), ct).ConfigureAwait(false);
    }

    private static bool IsRepresentable(IReadOnlyList<OfferDto> offers) =>
        offers.Count is >= 1 and <= MaximumOffers
        && offers.All(static offer => offer.AddOns.Count <= MaximumAddOnsPerOffer);
}
