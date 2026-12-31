using ErrorOr;
using SharedKernel.Core.Database;
using Teck.Cloud.Commerce.Contracts;
using Teck.Cloud.Commerce.Orders.Application.Orders.ReadModels;
using Teck.Cloud.Commerce.Orders.Domain.Common;
using Wolverine.Attributes;

namespace Teck.Cloud.Commerce.Orders.Application.Catalog.Features.GetAdminCatalog.V1;

/// <summary>Admin catalog handler enforcing the staff representation envelope.</summary>
[NonTransactional]
public static class GetAdminCatalogHandler
{
    private const int MaximumOffers = 20;
    private const int MaximumAddOnsPerOffer = 20;
    private const int MaximumOfferIdLength = 64;
    private const int MaximumDisplayNameLength = 120;
    private const int MaximumAddOnCodeLength = 64;

    /// <summary>Projects the eligible catalog if staff response bounds can represent it.</summary>
    /// <param name="query">The query.</param>
    /// <param name="orders">An unused read dependency retained by the query-handler contract.</param>
    /// <param name="catalog">The server catalog.</param>
    /// <param name="cancellationToken">Operation cancellation.</param>
    /// <returns>The typed eligible offers, or a sanitized dependency failure.</returns>
    public static Task<ErrorOr<IReadOnlyList<CatalogOffer>>> HandleAsync(
        GetAdminCatalogQuery query,
        IGenericReadRepository<OrderReadModel, Guid> orders,
        CatalogService catalog,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(catalog);
        cancellationToken.ThrowIfCancellationRequested();
        _ = orders;
        var offers = catalog.GetOffers(query.TenantId);
        return IsRepresentable(offers)
            ? ErrorOrFactory.FromAsync(offers)
            : Task.FromResult<ErrorOr<IReadOnlyList<CatalogOffer>>>(
                Error.Failure(CommerceErrorCodes.DependencyUnavailable, "The catalog cannot be represented for staff review."));
    }

    private static bool IsRepresentable(IReadOnlyList<CatalogOffer> offers) =>
        offers.Count is >= 1 and <= MaximumOffers
        && offers.All(IsRepresentableOffer);

    private static bool IsRepresentableOffer(CatalogOffer offer) =>
        IsBoundedText(offer.OfferId, MaximumOfferIdLength)
        && IsBoundedText(offer.DisplayName, MaximumDisplayNameLength)
        && offer.AddOns.Count <= MaximumAddOnsPerOffer
        && offer.AddOns.All(addOn => IsRepresentableAddOn(addOn, offer.ProductFamilyId));

    private static bool IsRepresentableAddOn(CatalogAddOn addOn, ProductFamilyId offerFamilyId) =>
        IsAddOnCode(addOn.Code)
        && addOn.ProductFamilyId.Equals(offerFamilyId)
        && IsBoundedText(addOn.DisplayName, MaximumDisplayNameLength);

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
