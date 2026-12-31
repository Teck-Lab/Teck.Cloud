using Riok.Mapperly.Abstractions;
using Teck.Cloud.Commerce.Orders.Application.Orders.Responses;
using Teck.Cloud.Commerce.Orders.Domain.Common;
using ApplicationCatalogOffer = Teck.Cloud.Commerce.Orders.Application.Catalog.CatalogOffer;

namespace Teck.Cloud.Commerce.Orders.Host.Http.Common;

[Mapper(EnumNamingStrategy = EnumNamingStrategy.CamelCase)]
internal static partial class CatalogOfferMapper
{
    internal static partial CatalogOffer ToResponse(OfferDto offer);

    internal static CatalogOffer ToResponse(ApplicationCatalogOffer offer)
    {
        var addOns = offer.AddOns
            .Select(static addOn => new AddOnDto(
                addOn.Code,
                addOn.ProductFamilyId.Value,
                addOn.DisplayName,
                ToMoney(addOn.Price)))
            .ToArray();
        return new CatalogOffer(
            offer.OfferId,
            offer.ProductFamilyId.Value,
            offer.Tier == Tier.Dedicated ? "dedicated" : "shared",
            offer.DisplayName,
            ToMoney(offer.BasePrice),
            addOns);
    }

    private static MoneyDto ToMoney(Money money) => new(money.AmountMinor, money.Currency);
}
