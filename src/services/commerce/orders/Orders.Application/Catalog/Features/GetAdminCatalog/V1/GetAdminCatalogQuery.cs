using ErrorOr;
using SharedKernel.Core.CQRS;
using SharedKernel.Core.MultiTenancy;

namespace Teck.Cloud.Commerce.Orders.Application.Catalog.Features.GetAdminCatalog.V1;

/// <summary>Reads the selected tenant's catalog for staff representation.</summary>
/// <param name="TenantId">The validated tenant id.</param>
public sealed record GetAdminCatalogQuery(string TenantId)
    : IQuery<ErrorOr<IReadOnlyList<CatalogOffer>>>, ITenantMessage;
