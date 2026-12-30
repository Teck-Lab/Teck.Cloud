using Riok.Mapperly.Abstractions;
using Teck.Cloud.Commerce.Orders.Application.Orders.Responses;

namespace Teck.Cloud.Commerce.Orders.Host.Http.Common;

[Mapper(EnumNamingStrategy = EnumNamingStrategy.CamelCase)]
internal static partial class CatalogOfferMapper
{
    internal static partial CatalogOffer ToResponse(OfferDto offer);
}
