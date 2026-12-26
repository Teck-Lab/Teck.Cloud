using System.Globalization;

namespace Teck.Cloud.AppHost.Commerce;

internal sealed record Payment(Guid TenantId, Guid OrderId, Guid SubscriptionId, string Key, string[] Prices, DateTimeOffset Created, DateTimeOffset? PaidAt = null)
{
    internal string SessionId { get; } = "cs_test_" + Guid.NewGuid().ToString("N");

    internal string Subscription => "sub_test_" + OrderId.ToString("N");

    internal string Invoice => "in_test_" + OrderId.ToString("N");

    internal string Charge => "ch_" + OrderId.ToString("N");

    internal string Intent => "pi_" + OrderId.ToString("N");

    private bool Paid => PaidAt.HasValue;

    private long Start => (PaidAt ?? Created).ToUnixTimeSeconds();

    private long End => (PaidAt ?? Created).AddMonths(1).ToUnixTimeSeconds();

    private int Total => Prices.Sum(Amount);

    private string Customer => "cus_test_" + OrderId.ToString("N");

    private object Metadata => new { orderId = OrderId, tenantId = TenantId, subscriptionId = SubscriptionId };

    internal static object List(IEnumerable<object> data) => new { @object = "list", has_more = false, data };

    internal static int Amount(string id) => id switch
    {
        "price_shared_fixture" => 1000,
        "price_dedicated_fixture" => 3000,
        "price_replica_fixture" => 500,
        _ => throw new InvalidOperationException("Unknown price."),
    };

    internal static object Price(string id) => new
    {
        id,
        @object = "price",
        active = true,
        type = "recurring",
        currency = "usd",
        unit_amount = Amount(id),
        recurring = new { interval = "month", interval_count = 1 },
        livemode = false,
        product = "prod_commerce_fixture",
    };

    internal object Session(string origin) => new
    {
        id = SessionId,
        @object = "checkout.session",
        mode = "subscription",
        status = Paid ? "complete" : "open",
        payment_status = Paid ? "paid" : "unpaid",
        amount_total = Total,
        currency = "usd",
        client_reference_id = OrderId,
        customer = Customer,
        subscription = Paid ? Subscription : null,
        invoice = Paid ? Invoice : null,
        url = origin + "/c/pay/" + SessionId,
        expires_at = Created.AddHours(24).ToUnixTimeSeconds(),
        created = Created.ToUnixTimeSeconds(),
        livemode = false,
        metadata = Metadata,
    };

    internal object LineItems() => List(Prices.Select(id => new
    {
        id = "li_" + id,
        @object = "line_item",
        amount = Amount(id),
        currency = "usd",
        quantity = 1,
        price = Price(id),
    }));

    internal object SubscriptionPayload() => new
    {
        id = Subscription,
        @object = "subscription",
        status = "active",
        customer = Customer,
        current_period_start = Start,
        current_period_end = End,
        latest_invoice = Invoice,
        currency = "usd",
        livemode = false,
        metadata = Metadata,
        items = List(Prices.Select(id => new
        {
            id = "si_" + id,
            @object = "subscription_item",
            quantity = 1,
            price = Price(id),
            current_period_start = Start,
            current_period_end = End,
        })),
    };

    internal object InvoicePayload() => new
    {
        id = Invoice,
        @object = "invoice",
        status = Paid ? "paid" : "open",
        paid = Paid,
        amount_paid = Paid ? Total : 0,
        amount_remaining = Paid ? 0 : Total,
        amount_due = Paid ? 0 : Total,
        currency = "usd",
        livemode = false,
        subscription = Subscription,
        customer = Customer,
        period_start = Start,
        period_end = End,
        status_transitions = new { },
        payments = Payments(),
        parent = new { type = "subscription_details", subscription_details = new { subscription = Subscription, metadata = Metadata } },
        lines = List(Prices.Select(id => new
        {
            id = "il_" + id,
            @object = "line_item",
            amount = Amount(id),
            currency = "usd",
            quantity = 1,
            period = new { start = Start, end = End },
            parent = new { type = "subscription_item_details", subscription_item_details = new { subscription = Subscription, subscription_item = "si_" + id, proration = false } },
            pricing = new { type = "price_details", price_details = new { price = id, product = "prod_commerce_fixture" }, unit_amount_decimal = Amount(id).ToString(CultureInfo.InvariantCulture) },
        })),
    };

    internal object Payments() => List([
        new
        {
        id = "inpay_" + OrderId.ToString("N"), @object = "invoice_payment", status = Paid ? "paid" : "open", amount_paid = Paid ? Total : 0,
        amount_requested = Total, currency = "usd", invoice = Invoice, livemode = false,
        payment = new { type = "charge", charge = Charge, payment_intent = Intent },
        },
    ]);

    internal object ChargePayload() => new
    {
        id = Charge,
        @object = "charge",
        livemode = false,
        paid = Paid,
        currency = "usd",
        amount = Total,
        amount_refunded = 0,
        refunded = false,
        disputed = false,
        payment_intent = Intent,
        metadata = Metadata,
    };

    internal object IntentPayload() => new
    {
        id = Intent,
        @object = "payment_intent",
        amount = Total,
        currency = "usd",
        livemode = false,
        latest_charge = Charge,
        status = Paid ? "succeeded" : "requires_payment_method",
        metadata = Metadata,
    };
}
