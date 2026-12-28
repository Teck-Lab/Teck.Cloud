using ErrorOr;
using SharedKernel.Core.CQRS;
using SharedKernel.Core.MultiTenancy;
using Teck.Cloud.Commerce.Orders.Application.Orders.Responses;

namespace Teck.Cloud.Commerce.Orders.Application.Orders.Features.GetAdminWorkspace.V1;

/// <summary>Reads the bounded recent order summaries for one authorized active organization.</summary>
/// <param name="TenantId">The validated customer organization UUID.</param>
public sealed record GetAdminWorkspaceQuery(string TenantId)
    : IQuery<ErrorOr<IReadOnlyList<OrderSummaryDto>>>, ITenantMessage;
