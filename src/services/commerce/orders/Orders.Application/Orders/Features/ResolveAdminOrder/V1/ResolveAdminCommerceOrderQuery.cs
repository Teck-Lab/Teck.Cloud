using ErrorOr;
using SharedKernel.Core.CQRS;
using Teck.Cloud.Commerce.Orders.Application.Orders.Ports;
using Teck.Cloud.Commerce.Orders.Application.Orders.Responses;

namespace Teck.Cloud.Commerce.Orders.Application.Orders.Features.ResolveAdminOrder.V1;

/// <summary>Resolves the owning active organization for one exact order identifier inside the staff grant scope.</summary>
/// <param name="Scope">The resolved staff grant scope.</param>
/// <param name="OrderId">The exact order identifier supplied by the caller.</param>
public sealed record ResolveAdminCommerceOrderQuery(
    StaffGrantScope Scope,
    string OrderId)
    : IQuery<ErrorOr<OrganizationDto>>;
