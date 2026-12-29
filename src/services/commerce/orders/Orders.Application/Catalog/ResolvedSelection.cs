using Teck.Cloud.Commerce.Orders.Application.Orders.Ports;
using Teck.Cloud.Commerce.Orders.Domain.Common;

namespace Teck.Cloud.Commerce.Orders.Application.Catalog;

/// <summary>A server-priced selection.</summary>
/// <param name="Tier">The resolved tier.</param>
/// <param name="ProductFamilyId">The resolved product family id.</param>
/// <param name="Total">The snapshot total.</param>
/// <param name="Price">The provider price request lines.</param>
public sealed record ResolvedSelection(Tier Tier, string ProductFamilyId, Money Total, BillingPrice Price);
