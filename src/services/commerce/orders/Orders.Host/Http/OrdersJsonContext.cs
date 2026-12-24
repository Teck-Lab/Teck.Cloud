using System.Text.Json.Serialization;
using Teck.Cloud.Commerce.Orders.Application.Orders.Responses;
using Teck.Cloud.Commerce.Orders.Host.Http.CreateCommerceOrder;
using Teck.Cloud.Commerce.Orders.Host.Http.DecideAdminCommerceOrder;
using Teck.Cloud.Commerce.Orders.Host.Http.GetAdminCommerceOrder;
using Teck.Cloud.Commerce.Orders.Host.Http.GetCommerceCatalog;
using Teck.Cloud.Commerce.Orders.Host.Http.GetCommerceOrder;
using Teck.Cloud.Commerce.Orders.Host.Http.PutCommerceBasket;
using Teck.Cloud.Commerce.Orders.Host.Http.RecordAdminPlacementEvidence;

namespace Teck.Cloud.Commerce.Orders.Host.Http;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    AllowDuplicateProperties = false,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    RespectNullableAnnotations = true,
    GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(PutCommerceBasketRequest))]
[JsonSerializable(typeof(CreateCommerceOrderRequest))]
[JsonSerializable(typeof(DecideAdminCommerceOrderRequest))]
[JsonSerializable(typeof(RecordAdminPlacementEvidenceRequest))]
[JsonSerializable(typeof(CatalogResponse))]
[JsonSerializable(typeof(BasketDto))]
[JsonSerializable(typeof(CheckoutResponse))]
[JsonSerializable(typeof(GetCommerceOrderRequest))]
[JsonSerializable(typeof(CustomerOrderResponse))]
[JsonSerializable(typeof(AdminOrderResponse))]
[JsonSerializable(typeof(PagedResultDto<CustomerOrderResponse>))]
[JsonSerializable(typeof(PagedResultDto<AdminOrderResponse>))]
[JsonSerializable(typeof(Microsoft.AspNetCore.Mvc.ProblemDetails))]
internal sealed partial class OrdersJsonContext : JsonSerializerContext;
