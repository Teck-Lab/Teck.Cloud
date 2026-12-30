using ErrorOr;
using FastEndpoints;
using Keycloak.AuthServices.Authorization;
using SharedKernel.Core.MultiTenancy;
using SharedKernel.Infrastructure.Hosting;
using SharedKernel.Infrastructure.Http;
using SharedKernel.Infrastructure.MultiTenancy;
using Teck.Cloud.Commerce.Contracts;
using Teck.Cloud.Commerce.Orders.Application.Catalog.Features.GetCatalog.V1;
using Teck.Cloud.Commerce.Orders.Application.Orders.Responses;
using Teck.Cloud.Commerce.Orders.Domain.Common;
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
    private const int MaximumOfferIdLength = 64;
    private const int MaximumDisplayNameLength = 120;
    private const int MaximumAddOnCodeLength = 64;
    private const long MaximumSafeInteger = 9_007_199_254_740_991;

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
            .WithMetadata(OperationScope.AdministrativeTenant("tenantId", CommerceAuth.OrdersReadPolicy))
            .WithMetadata(PublicOperationMetadata.Instance));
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
        && offers.All(IsRepresentableOffer);

    private static bool IsRepresentableOffer(OfferDto offer) =>
        IsBoundedText(offer.OfferId, MaximumOfferIdLength)
        && ProductFamilyIds.IsValid(offer.ProductFamilyId)
        && IsBoundedText(offer.DisplayName, MaximumDisplayNameLength)
        && IsRepresentableMoney(offer.BasePrice)
        && offer.AddOns.Count <= MaximumAddOnsPerOffer
        && offer.AddOns.All(addOn => IsRepresentableAddOn(addOn, offer.ProductFamilyId));

    private static bool IsRepresentableAddOn(AddOnDto addOn, string offerFamilyId) =>
        IsAddOnCode(addOn.Code)
        && ProductFamilyIds.IsValid(addOn.ProductFamilyId)
        && string.Equals(addOn.ProductFamilyId, offerFamilyId, StringComparison.Ordinal)
        && IsBoundedText(addOn.DisplayName, MaximumDisplayNameLength)
        && IsRepresentableMoney(addOn.Price);

    private static bool IsRepresentableMoney(MoneyDto money) =>
        money.AmountMinor is >= 1 and <= MaximumSafeInteger
        && money.Currency is { Length: 3 } currency
        && currency[0] is >= 'A' and <= 'Z'
        && currency[1] is >= 'A' and <= 'Z'
        && currency[2] is >= 'A' and <= 'Z';

    private static bool IsAddOnCode(string code)
    {
        if (code is not { Length: >= 1 and <= MaximumAddOnCodeLength }
            || code[0] is not ((>= 'A' and <= 'Z') or (>= 'a' and <= 'z')))
        {
            return false;
        }

        for (var index = 1; index < code.Length; index++)
        {
            if (code[index] is not ((>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_' or '-'))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsBoundedText(string value, int maximumRunes)
    {
        var count = 0;
        for (var index = 0; index < value.Length;)
        {
            index += char.IsSurrogatePair(value, index) ? 2 : 1;
            count++;
            if (count > maximumRunes)
            {
                return false;
            }
        }

        return count >= 1;
    }
}
