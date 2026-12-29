namespace Teck.Cloud.Commerce.Orders.Host.Http.Common;

/// <summary>Offers available to the authenticated or selected tenant.</summary>
/// <param name="Offers">Offers in catalogue order.</param>
public sealed record CatalogResponse(IEnumerable<CatalogOffer> Offers);
