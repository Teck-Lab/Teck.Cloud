using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Teck.Cloud.AppHost.Commerce;

internal sealed class Provider(RunSettings run, HttpClient http)
{
    private const string CheckoutPage = "<!doctype html><title>Commerce test checkout</title><h1>Test checkout</h1>" +
        "<form method='post'><button>Pay</button></form><a href='?cancel=true'>Return without paying</a>";

    private readonly ConcurrentDictionary<Guid, Payment> _sessions = new();

    internal void Map(WebApplication application)
    {
        _ = application.MapGet("/c/pay/{id}", (string id, HttpRequest request) =>
        {
            var session = Find(id);
            return request.Query.ContainsKey("cancel")
                ? Results.Redirect(ReturnUrl(session))
                : Results.Content(CheckoutPage, "text/html");
        });
        _ = application.MapPost("/c/pay/{id}", PayAsync);
        var api = application.MapGroup("/v1");
        var authorization = "Bearer sk_test_" + run.Secret("stripe");
        _ = api.AddEndpointFilter((context, next) =>
            string.Equals(context.HttpContext.Request.Headers.Authorization, authorization, StringComparison.Ordinal)
                ? next(context)
                : ValueTask.FromResult<object?>(Results.Unauthorized()));
        _ = api.MapGet("/prices/{id}", (string id) => Payment.Price(id));
        _ = api.MapGet("/account", () => new { @object = "account", id = RunSettings.Account, livemode = false });
        _ = api.MapGet("/customers/{id}", (string id) => new { @object = "customer", id, livemode = false });
        _ = api.MapPost("/checkout/sessions", CreateAsync);
        _ = api.MapGet("/checkout/sessions/{id}", (string id) => Find(id).Session(run.BrowserPayment));
        _ = api.MapGet("/checkout/sessions/{id}/line_items", (string id) => Find(id).LineItems());
        _ = api.MapGet("/checkout/sessions", (HttpRequest req) => Payment.List(_sessions.Values
            .Where(s => !req.Query.ContainsKey("subscription") || req.Query["subscription"].Equals(s.Subscription))
            .Select(s => s.Session(run.BrowserPayment))));
        _ = api.MapGet("/subscriptions/{id}", (string id) => Find(id).SubscriptionPayload());
        _ = api.MapGet("/subscriptions/search", (string query) => new
        {
            @object = "search_result",
            url = "/v1/subscriptions/search",
            has_more = false,
            data = _sessions.Values.Where(s => s.PaidAt.HasValue && query.Contains(s.OrderId.ToString("D"), StringComparison.Ordinal)).Select(s => s.SubscriptionPayload()),
        });
        _ = api.MapGet("/invoices/{id}", (string id) => Find(id).InvoicePayload());
        _ = api.MapGet("/invoices", (string subscription) => Payment.List([Find(subscription).InvoicePayload()]));
        _ = api.MapGet("/invoice_payments", (string invoice) => Find(invoice).Payments());
        _ = api.MapGet("/charges/{id}", (string id) => Find(id).ChargePayload());
        _ = api.MapGet("/payment_intents/{id}", (string id) => Find(id).IntentPayload());
        _ = api.MapGet("/refunds", () => Payment.List([]));
        _ = api.MapGet("/disputes", () => Payment.List([]));
    }

    internal async Task<IResult> BindAsync(HttpRequest request, string tier, Guid orderId, CancellationToken token)
    {
        if (!string.Equals(request.Headers.Authorization, "Bearer " + run.Secret("control"), StringComparison.Ordinal))
        {
            return Results.Unauthorized();
        }

        if (!run.Tenants.TryGetValue(tier, out var tenant) || !_sessions.TryGetValue(tenant, out var payment)
            || payment.OrderId != orderId || !payment.PaidAt.HasValue)
        {
            return Results.Conflict();
        }

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(45));
        return await Provisioning.TryBindAsync(run, tier, payment, limit.Token).ConfigureAwait(false)
            ? Results.Ok(new { subscriptionId = payment.SubscriptionId })
            : throw new InvalidOperationException("No approved provider binding.");
    }

    internal async Task<int> BindApprovedAsync(CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(45));
        var count = 0;
        foreach (var payment in _sessions.Values.Where(p => p.PaidAt.HasValue))
        {
            var tier = run.Tenants.Single(t => t.Value == payment.TenantId).Key;
            if (await Provisioning.TryBindAsync(run, tier, payment, limit.Token).ConfigureAwait(false))
            {
                count++;
            }
        }

        return count;
    }

    private string ReturnUrl(Payment payment) => run.BrowserOrigin("storefront") + "/orders/" + payment.OrderId.ToString("D");

    private Payment Find(string id) => _sessions.Values.Single(s =>
        string.Equals(s.SessionId, id, StringComparison.Ordinal) || string.Equals(s.Subscription, id, StringComparison.Ordinal)
        || string.Equals(s.Invoice, id, StringComparison.Ordinal) || string.Equals(s.Charge, id, StringComparison.Ordinal)
        || string.Equals(s.Intent, id, StringComparison.Ordinal));

    private async Task<IResult> CreateAsync(HttpRequest request, CancellationToken token)
    {
        var form = await request.ReadFormAsync(token).ConfigureAwait(false);
        var tenant = Guid.Parse(form["metadata[tenantId]"].ToString());
        var order = Guid.Parse(form["metadata[orderId]"].ToString());
        var subscription = Guid.Parse(form["metadata[subscriptionId]"].ToString());
        var key = request.Headers["Idempotency-Key"].ToString();
        var prices = form.Keys.Where(k => k.StartsWith("line_items[", StringComparison.Ordinal) && k.EndsWith("[price]", StringComparison.Ordinal))
            .Select(k => form[k].ToString()).Order(StringComparer.Ordinal).ToArray();
        string[] expected = tenant == run.Tenants["dedicated"] ? ["price_dedicated_fixture", "price_replica_fixture"] : ["price_shared_fixture"];
        var validPrices = prices.SequenceEqual(expected, StringComparer.Ordinal)
            || (run.Interactive && prices is ["price_shared_fixture"] or ["price_dedicated_fixture"]);
        if (!run.Tenants.ContainsValue(tenant) || string.IsNullOrEmpty(key) || !validPrices
            || !form["mode"].Equals("subscription") || !form["client_reference_id"].Equals(order.ToString("D")))
        {
            return Results.BadRequest();
        }

        // The test driver binds by tenant. In interactive sessions a buyer may place multiple orders.
        var state = _sessions.GetOrAdd(run.Interactive ? order : tenant, static (_, data) => new Payment(data.tenant, data.order, data.subscription, data.key, data.prices, DateTimeOffset.UtcNow), (tenant, order, subscription, key, prices));
        return state.OrderId == order && state.SubscriptionId == subscription && string.Equals(state.Key, key, StringComparison.Ordinal)
            ? Results.Json(state.Session(run.BrowserPayment))
            : Results.Conflict();
    }

    private async Task<IResult> PayAsync(string id, HttpRequest request, CancellationToken token)
    {
        var session = Find(id);
        var now = DateTimeOffset.UtcNow;
        var paid = session with { PaidAt = now };
        if (!string.Equals(request.Headers.Origin, run.BrowserPayment, StringComparison.Ordinal) || session.PaidAt.HasValue
            || !_sessions.TryUpdate(run.Interactive ? session.OrderId : session.TenantId, paid, session))
        {
            return Results.Conflict();
        }

        var payload = JsonSerializer.Serialize(new
        {
            id = "evt_" + Guid.NewGuid().ToString("N"),
            @object = "event",
            api_version = "2025-10-29.clover",
            created = now.ToUnixTimeSeconds(),
            livemode = false,
            type = "checkout.session.completed",
            account = RunSettings.Account,
            request = (object?)null,
            data = new { @object = paid.Session(run.BrowserPayment) },
        });
        var timestamp = now.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        var digest = HMACSHA256.HashData(Encoding.UTF8.GetBytes("whsec_" + run.Secret("webhook")), Encoding.UTF8.GetBytes(timestamp + "." + payload));
        using var notification = new HttpRequestMessage(HttpMethod.Post, new Uri(run.Origin("orders") + "/internal/billing/stripe/v1/webhook"))
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json"),
        };
        notification.Headers.Add("Stripe-Signature", "t=" + timestamp + ",v1=" + Convert.ToHexStringLower(digest));
        using var result = await http.SendAsync(notification, token).ConfigureAwait(false);
        _ = result.EnsureSuccessStatusCode();
        return Results.Redirect(ReturnUrl(paid));
    }
}
