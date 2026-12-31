using Teck.Cloud.Commerce.Orders.Domain.Common;

namespace Teck.Cloud.Commerce.Orders.Application.Catalog;

/// <summary>An advertised add-on.</summary>
/// <param name="Code">The add-on code.</param>
/// <param name="ProductFamilyId">The owning offer's validated opaque product family id.</param>
/// <param name="DisplayName">The display name.</param>
/// <param name="Price">The validated monthly price.</param>
public sealed record CatalogAddOn(string Code, ProductFamilyId ProductFamilyId, string DisplayName, Money Price);
