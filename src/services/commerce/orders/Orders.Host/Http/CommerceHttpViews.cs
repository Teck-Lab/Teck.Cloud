using System.Globalization;
using System.Text.Json;
using Teck.Cloud.Commerce.Orders.Application.Orders.Responses;
using Teck.Cloud.Commerce.Orders.Domain.Common;
using LicensingV2 = Teck.Cloud.Commerce.Licensing.V2;

namespace Teck.Cloud.Commerce.Orders.Host.Http;

/// <summary>Projects customer HTTP responses and owns the shared web JSON options.</summary>
internal static class CommerceHttpViews
{
    internal static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    internal static object ToOfferView(OfferDto offer) => new
    {
        offerId = offer.OfferId,
        tier = offer.Tier == Tier.Shared ? "shared" : "dedicated",
        displayName = offer.DisplayName,
        basePrice = new { amountMinor = offer.BasePrice.AmountMinor, currency = offer.BasePrice.Currency },
        addOns = offer.AddOns.Select(static addOn => new
        {
            code = addOn.Code,
            displayName = addOn.DisplayName,
            price = new { amountMinor = addOn.Price.AmountMinor, currency = addOn.Price.Currency },
        }),
    };

    internal static object ToCustomerOrderView(CustomerOrderDto order, LicensingV2.LicenseEnvelope? license) => new
    {
        orderId = order.OrderId,
        subscriptionId = order.SubscriptionId,
        tier = order.Tier == Tier.Shared ? "shared" : "dedicated",
        addOnCodes = order.AddOnCodes,
        total = new { amountMinor = order.Total.AmountMinor, currency = order.Total.Currency },
        status = Status(order.Status),
        revision = order.Revision,
        createdAt = FormatInstant(order.CreatedAt),
        updatedAt = FormatInstant(order.UpdatedAt),
        license = license is null
            ? null
            : new
            {
                document = license.Document,
                keyId = license.KeyId,
                revision = license.Revision,
                expiresAt = FormatInstant(license.ExpiresAt.ToDateTimeOffset()),
            },
    };

    internal static object ToBasketView(BasketDto basket) => new
    {
        selection = basket.Selection is null
            ? null
            : new { offerId = basket.Selection.OfferId, addOnCodes = basket.Selection.AddOnCodes },
        revision = basket.Revision,
        total = basket.Total is null
            ? null
            : new { amountMinor = basket.Total.AmountMinor, currency = basket.Total.Currency },
    };

    internal static int CompareCustomerOrders(CustomerOrderDto left, CustomerOrderDto right)
    {
        var byUpdatedAt = right.UpdatedAt.CompareTo(left.UpdatedAt);
        return byUpdatedAt != 0
            ? byUpdatedAt
            : string.CompareOrdinal(left.OrderId.ToString("D"), right.OrderId.ToString("D"));
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Style", "IDE0066:Use switch expression", Justification = "Unknown numeric enum values must remain safe.")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Style", "IDE0010:Populate switch", Justification = "Unknown numeric enum values must remain safe.")]
    internal static string Status(OrderStatus status)
    {
        switch (status)
        {
            case OrderStatus.PendingApproval:
                return "pendingApproval";
            case OrderStatus.PendingReadiness:
                return "pendingReadiness";
            case OrderStatus.Active:
                return "active";
            case OrderStatus.Rejected:
                return "rejected";
            case OrderStatus.Failed:
                return "failed";
            default:
                return "pendingPayment";
        }
    }

    private static string FormatInstant(DateTimeOffset value)
    {
        var text = value.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'", CultureInfo.InvariantCulture);
        return text.Replace(".Z", "Z", StringComparison.Ordinal);
    }
}
