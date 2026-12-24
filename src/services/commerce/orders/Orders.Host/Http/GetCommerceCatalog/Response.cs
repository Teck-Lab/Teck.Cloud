namespace Teck.Cloud.Commerce.Orders.Host.Http.GetCommerceCatalog;

/// <summary>Offers available to the authenticated tenant.</summary>
/// <param name="Offers">Offers in catalogue order.</param>
public sealed record CatalogResponse(IEnumerable<CatalogOffer> Offers);
