using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Shouldly;
using Teck.Cloud.AppHost;
using Xunit;

namespace AppHost.UnitTests;

/// <summary>Development must never silently select real payment credentials.</summary>
public sealed class StripeSandboxTests
{
    /// <summary>A key in the shell does not activate Stripe.</summary>
    [Fact]
    public void SimulatorIsDefault()
    {
        using var config = new ConfigurationManager { ["STRIPE_API_KEY"] = "unused" };
        StripeSandbox.FromConfiguration(config).ShouldBeNull();
    }

    /// <summary>Only test credentials and known proxy destinations are accepted.</summary>
    /// <param name="prefix">Key family.</param>
    /// <param name="address">Optional API override.</param>
    [Theory]
    [InlineData("", null)]
    [InlineData("sk_live_", null)]
    [InlineData("rk_live_", null)]
    [InlineData("rk_test_", "https://example.org")]
    [InlineData("sk_test_", "http://127.0.0.1:8083@other.example")]
    public void RejectsUnsafeConfiguration(string prefix, string? address)
    {
        using var config = new ConfigurationManager
        {
            ["Commerce:StripeSandbox"] = "true",
            ["STRIPE_API_KEY"] = prefix + Guid.NewGuid().ToString("N"),
            ["TECK_STRIPE_API_BASE"] = address,
        };
        _ = Should.Throw<InvalidOperationException>(() => StripeSandbox.FromConfiguration(config));
    }

    /// <summary>Docker and the private worker proxy both use test-only credentials.</summary>
    /// <param name="worker">Use the worker's loopback proxy.</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AcceptsDevelopmentBindings(bool worker)
    {
        using var config = new ConfigurationManager
        {
            ["Commerce:StripeSandbox"] = "true",
            ["STRIPE_API_KEY"] = worker ? "rk_test_teck_worker_proxy" : "rk_test_" + Guid.NewGuid().ToString("N"),
            ["TECK_STRIPE_API_BASE"] = worker ? "http://127.0.0.1:8083" : null,
        };
        using var sandbox = StripeSandbox.FromConfiguration(config);
        _ = sandbox.ShouldNotBeNull();
    }

    /// <summary>Only the configured recurring prices can back the Commerce offers.</summary>
    [Fact]
    public void ResolvesCatalogByLookupKey()
    {
        var values = StripeSandbox.Catalog(Account(), Prices());
        values["AccountId"].ShouldBe("acct_sandbox");
        values["PriceIds__postgres-dedicated-monthly"].ShouldBe("price_2");
        values["PriceIds__postgres-shared-monthly"].ShouldBe("price_1");
        values["PriceIds__replicaReadAccess"].ShouldBe("price_3");
    }

    /// <summary>Reject live, missing and incompatible prices instead of simulating a payment.</summary>
    /// <param name="live">Whether these prices are live.</param>
    /// <param name="amount">Shared tier in USD cents.</param>
    /// <param name="interval">Recurring billing interval.</param>
    /// <param name="count">Number of prices returned.</param>
    [Theory]
    [InlineData(true, 1000, "month", 3)]
    [InlineData(false, 999, "month", 3)]
    [InlineData(false, 1000, "year", 3)]
    [InlineData(false, 1000, "month", 2)]
    public void RejectsMismatchedCatalog(bool live, int amount, string interval, int count) =>
        Should.Throw<InvalidOperationException>(() => StripeSandbox.Catalog(Account(), Prices(live, amount, interval, count)));

    private static JsonElement Account() => JsonSerializer.SerializeToElement(new { id = "acct_sandbox" });

    private static JsonElement Prices(bool live = false, int amount = 1000, string interval = "month", int count = 3)
    {
        var data = new[]
        {
            ("price_2", "postgres-dedicated-monthly", 3000),
            ("price_1", "postgres-shared-monthly", amount),
            ("price_3", "replicaReadAccess", 500),
        }.Take(count).Select(price => new
        {
            id = price.Item1,
            lookup_key = price.Item2,
            currency = "usd",
            unit_amount = price.Item3,
            livemode = live,
            active = true,
            recurring = new { interval, interval_count = 1 },
        });
        return JsonSerializer.SerializeToElement(new { data });
    }
}
