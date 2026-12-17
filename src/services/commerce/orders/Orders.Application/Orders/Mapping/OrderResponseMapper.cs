using Riok.Mapperly.Abstractions;
using Teck.Cloud.Commerce.Orders.Application.Orders.ReadModels;
using Teck.Cloud.Commerce.Orders.Application.Orders.Responses;
using Teck.Cloud.Commerce.Orders.Domain.Aggregates.Baskets;
using Teck.Cloud.Commerce.Orders.Domain.Aggregates.OrderAudit;
using Teck.Cloud.Commerce.Orders.Domain.Aggregates.Orders;

namespace Teck.Cloud.Commerce.Orders.Application.Orders.Mapping;

/// <summary>Generated structural projections from loaded Orders aggregates and read models.</summary>
[Mapper(
    AutoUserMappings = false,
    PropertyNameMappingStrategy = PropertyNameMappingStrategy.CaseInsensitive,
    RequiredMappingStrategy = RequiredMappingStrategy.Target)]
internal static partial class OrderResponseMapper
{
    /// <summary>Projects a tracked order aggregate.</summary>
    /// <param name="order">The loaded order.</param>
    /// <returns>The order projection facts.</returns>
    [MapPropertyFromSource(nameof(OrderView.UpdatedAt), Use = nameof(ResolveOrderUpdatedAt))]
    internal static partial OrderView ToView(Order order);

    /// <summary>Projects a read-model order.</summary>
    /// <param name="order">The loaded read model.</param>
    /// <returns>The order projection facts.</returns>
    [MapPropertyFromSource(nameof(OrderView.AddOnCodes), Use = nameof(DecodeReadModelAddOnCodes))]
    [MapPropertyFromSource(nameof(OrderView.UpdatedAt), Use = nameof(ResolveReadModelUpdatedAt))]
    internal static partial OrderView ToView(OrderReadModel order);

    /// <summary>Projects one tracked audit entry.</summary>
    /// <param name="entry">The tracked entry.</param>
    /// <returns>The audit response.</returns>
    internal static partial AuditEntryDto ToAuditEntry(OrderAuditEntry entry);

    /// <summary>Projects one read-model audit entry.</summary>
    /// <param name="entry">The read-model entry.</param>
    /// <returns>The audit response.</returns>
    internal static partial AuditEntryDto ToAuditEntry(OrderAuditReadModel entry);

    /// <summary>Projects the tracked basket.</summary>
    /// <param name="basket">The loaded basket.</param>
    /// <returns>The basket response.</returns>
    internal static partial BasketDto ToBasket(Basket basket);

    /// <summary>Projects the read-model basket.</summary>
    /// <param name="basket">The loaded read model.</param>
    /// <returns>The basket response.</returns>
    [MapPropertyFromSource(nameof(BasketDto.Selection), Use = nameof(ResolveReadModelSelection))]
    [MapPropertyFromSource(nameof(BasketDto.Total), Use = nameof(ResolveReadModelTotal))]
    internal static partial BasketDto ToBasket(BasketReadModel basket);

    private static DateTimeOffset ResolveOrderUpdatedAt(Order order) => order.UpdatedOn ?? order.CreatedAt;

    private static DateTimeOffset ResolveReadModelUpdatedAt(OrderReadModel order) => order.UpdatedOn ?? order.CreatedAt;

    private static IReadOnlyList<string> DecodeReadModelAddOnCodes(OrderReadModel order) =>
        BasketSelection.DecodeAddOnCodes(order.AddOnCodesCsv);

    private static BasketSelectionDto? ResolveReadModelSelection(BasketReadModel basket) =>
        basket.OfferId is null
            ? null
            : new BasketSelectionDto(basket.OfferId, BasketSelection.DecodeAddOnCodes(basket.AddOnCodesCsv));

    private static MoneyDto? ResolveReadModelTotal(BasketReadModel basket) =>
        basket.TotalAmountMinor is { } amount && basket.TotalCurrency is { } currency
            ? new MoneyDto(amount, currency)
            : null;
}
