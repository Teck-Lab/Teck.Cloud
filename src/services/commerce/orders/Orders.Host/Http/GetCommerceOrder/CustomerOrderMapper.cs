using Riok.Mapperly.Abstractions;
using Teck.Cloud.Commerce.Orders.Application.Orders.Responses;
using Teck.Cloud.Commerce.Orders.Host.Grpc.Licensing;

namespace Teck.Cloud.Commerce.Orders.Host.Http.GetCommerceOrder;

[Mapper(EnumNamingStrategy = EnumNamingStrategy.CamelCase)]
internal static partial class CustomerOrderMapper
{
    internal static CustomerOrderResponse ToResponse(CommerceLicenseResolver.ResolvedOrder resolved)
    {
        var envelope = resolved.License is { } license
            ? new LicenseResponse(license.Document, license.KeyId, license.Revision, license.ExpiresAt.ToDateTime())
            : null;
        return Map(resolved.Order, envelope);
    }

    [MapperIgnoreSource(nameof(CustomerOrderDto.DesiredRevision))]
    private static partial CustomerOrderResponse Map(CustomerOrderDto order, LicenseResponse? license);

    private static DateTime ToUtc(DateTimeOffset instant) => instant.UtcDateTime;
}
