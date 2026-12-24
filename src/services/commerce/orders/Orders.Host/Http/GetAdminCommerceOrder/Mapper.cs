using Riok.Mapperly.Abstractions;
using Teck.Cloud.Commerce.Orders.Application.Orders.Responses;
using Teck.Cloud.Commerce.Orders.Domain.Common;

namespace Teck.Cloud.Commerce.Orders.Host.Http.GetAdminCommerceOrder;

[Mapper(EnumNamingStrategy = EnumNamingStrategy.CamelCase)]
internal static partial class AdminOrderMapper
{
    internal static partial AdminOrderResponse ToResponse(AdminOrderDto order);

    [MapEnum(EnumMappingStrategy.ByName, NamingStrategy = EnumNamingStrategy.SnakeCase)]
    private static partial string ToFailureCode(FulfillmentFailureCode failure);
}
