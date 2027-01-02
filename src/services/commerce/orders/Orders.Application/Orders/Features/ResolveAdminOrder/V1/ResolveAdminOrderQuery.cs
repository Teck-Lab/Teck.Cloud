using ErrorOr;
using SharedKernel.Core.CQRS;
using SharedKernel.Core.MultiTenancy;

namespace Teck.Cloud.Commerce.Orders.Application.Orders.Features.ResolveAdminOrder.V1;

/// <summary>Checks whether an exact order primary key exists in the current authorized tenant scope.</summary>
/// <param name="TenantId">The validated authorized tenant id.</param>
/// <param name="OrderId">The exact order identifier being resolved.</param>
public sealed record ResolveAdminOrderQuery(string TenantId, Guid OrderId)
    : IQuery<ErrorOr<bool>>, ITenantMessage;
