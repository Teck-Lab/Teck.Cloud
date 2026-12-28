using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Teck.Cloud.AppHost.Commerce;

namespace Teck.Cloud.AppHost;

/// <summary>One opt-in Stripe CLI listener for the lifetime of the development AppHost.</summary>
internal sealed class StripeSandbox : IDisposable
{
    internal const string Checkout = "https://checkout.stripe.com";
    private const string Api = "https://api.stripe.com";
    private const string Worker = "http://127.0.0.1:8083";
    private readonly string _key;
    private readonly string _api;
    private Process? _listener;
    private volatile bool _stopping;

    private StripeSandbox(string key, string api)
    {
        _key = key;
        _api = api;
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (_listener is null)
        {
            return;
        }

        _stopping = true;
        if (!_listener.HasExited)
        {
            _listener.Kill();
        }

        _listener.Dispose();
    }

    internal static StripeSandbox? FromConfiguration(IConfiguration configuration)
    {
        if (!configuration.GetValue<bool>("Commerce:StripeSandbox"))
        {
            return null;
        }

        var key = configuration["STRIPE_API_KEY"];
        var api = configuration["TECK_STRIPE_API_BASE"] ?? Api;
        return key is not { Length: >= 12 } || (!key.StartsWith("rk_test_", StringComparison.Ordinal) && !key.StartsWith("sk_test_", StringComparison.Ordinal))
            || api is not (Api or Worker) || (string.Equals(api, Worker, StringComparison.Ordinal) && !string.Equals(key, "rk_test_teck_worker_proxy", StringComparison.Ordinal))
            ? throw new InvalidOperationException("Stripe sandbox requires a test key and the Stripe API or worker proxy.")
            : new StripeSandbox(key, api);
    }

    internal static Dictionary<string, string> Catalog(JsonElement account, JsonElement prices)
    {
        var id = account.GetProperty("id").GetString();
        if (id?.StartsWith("acct_", StringComparison.Ordinal) != true)
        {
            throw new InvalidOperationException("Stripe sandbox account unavailable.");
        }

        var result = new Dictionary<string, string>(StringComparer.Ordinal) { ["AccountId"] = id };
        foreach (var (key, amount) in new[] { ("postgres-shared-monthly", 1000), ("postgres-dedicated-monthly", 3000), ("replicaReadAccess", 500) })
        {
            var price = prices.GetProperty("data").EnumerateArray().SingleOrDefault(item => item.GetProperty("lookup_key").ValueEquals(key));
            if (price.ValueKind != JsonValueKind.Object || price.GetProperty("livemode").GetBoolean() || !price.GetProperty("active").GetBoolean()
                || !price.GetProperty("currency").ValueEquals("usd") || price.GetProperty("unit_amount").GetInt32() != amount
                || price.GetProperty("recurring") is not { ValueKind: JsonValueKind.Object } recurring
                || !recurring.GetProperty("interval").ValueEquals("month") || recurring.GetProperty("interval_count").GetInt32() != 1
                || price.GetProperty("id").GetString() is not { } priceId || !priceId.StartsWith("price_", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("Missing or incompatible sandbox price for " + key);
            }

            result.Add("PriceIds__" + key, priceId);
        }

        return result;
    }

    internal async Task StartAsync(RunSettings settings, string appHostDirectory, string returnOrigin, Action stop, CancellationToken token)
    {
        var seed = new ProcessStartInfo(PreflightCommand.Find("node"))
        {
            ArgumentList = { Path.GetFullPath(Path.Combine(appHostDirectory, "../../../tools/stripe/seed.mjs")) },
        };
        seed.Environment["STRIPE_API_KEY"] = _key;
        seed.Environment["TECK_STRIPE_API_BASE"] = _api;
        var output = await PreflightCommand.RunAsync(
            seed, "Stripe catalog setup failed. Run node tools/stripe/seed.mjs from the repository root to diagnose.", 75, token).ConfigureAwait(false);
        using var catalog = JsonDocument.Parse(output);
        var values = Catalog(catalog.RootElement.GetProperty("account"), catalog.RootElement.GetProperty("prices"));
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(45));
        values["ApiBaseUrl"] = _api;
        values["CheckoutOrigin"] = Checkout;
        values["SecretKey"] = _key;
        values["WebhookSecret"] = await ListenAsync(settings.Origin("orders"), stop, limit.Token).ConfigureAwait(false);
        settings.UseSandbox(values, returnOrigin + "/orders/{orderId}");
        Console.WriteLine("Stripe sandbox listener ready.");
    }

    private async Task<string> ListenAsync(string orders, Action stop, CancellationToken token)
    {
        var ready = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var start = new ProcessStartInfo(PreflightCommand.Find("stripe"))
        {
            UseShellExecute = false,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            ArgumentList = { "listen", "--all-snapshot", "--color", "off", "--api-base", _api, "--forward-to", orders + "/internal/billing/stripe/v1/webhook" },
        };
        start.Environment["STRIPE_API_KEY"] = _key;
        start.Environment["STRIPE_NO_UPDATE_CHECK"] = "1";
        start.Environment["STRIPE_CLI_TELEMETRY_OPTOUT"] = "1";
        _listener = Process.Start(start) ?? throw new InvalidOperationException("Stripe CLI failed to start.");
        _listener.OutputDataReceived += Capture;
        _listener.ErrorDataReceived += Capture;
        _listener.Exited += (_, _) =>
        {
            if (!_stopping && !ready.TrySetException(new InvalidOperationException("Stripe listener exited. Check sandbox access and CLI permissions.")))
            {
                Console.Error.WriteLine("Stripe listener stopped unexpectedly. Stopping Commerce.");
                stop();
            }
        };
        _listener.EnableRaisingEvents = true;
        _listener.BeginOutputReadLine();
        _listener.BeginErrorReadLine();
        return await ready.Task.WaitAsync(token).ConfigureAwait(false);

        // Take the signing secret from this listener. Never echo CLI output into Aspire logs.
        void Capture(object sender, DataReceivedEventArgs args)
        {
            if (args.Data is { } line && line.Contains("Ready!", StringComparison.Ordinal))
            {
                var secret = line.Split(' ').FirstOrDefault(part => part.StartsWith("whsec_", StringComparison.Ordinal));
                if (secret is not null)
                {
                    _ = ready.TrySetResult(secret);
                }
            }
        }
    }
}
