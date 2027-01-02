using ErrorOr;
using SharedKernel.Core.CQRS;
using Teck.Cloud.Commerce.Orders.Application.Orders.Responses;

namespace Teck.Cloud.Commerce.Orders.Application.Orders.Features.ResolveAdminOrder.V1;

/// <summary>Resolves the owning active organization for one exact order identifier.</summary>
/// <param name="OrderId">The exact order identifier supplied by the caller.</param>
public sealed record ResolveAdminCommerceOrderQuery(
    string OrderId)
    : IQuery<ErrorOr<OrganizationDto>>;
