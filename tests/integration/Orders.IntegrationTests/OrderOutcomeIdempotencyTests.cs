using Shouldly;
using Teck.Cloud.Commerce.Orders.Domain.Aggregates.Baskets;
using Teck.Cloud.Commerce.Orders.Domain.Aggregates.Orders;
using Teck.Cloud.Commerce.Orders.Domain.Common;
using Xunit;

namespace Orders.IntegrationTests;

/// <summary>Order outcome idempotency independent of the transport envelope.</summary>
public sealed class OrderOutcomeIdempotencyTests
{
    /// <summary>Domain model boundaries reject absent validated money rather than accepting a default struct.</summary>
    [Fact]
    public void DomainBoundariesRejectAbsentMoney()
    {
        var now = DateTimeOffset.Parse("2026-12-08T00:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
        var selection = new BasketSelection("shared", []);
        var basket = Basket.CreateEmpty(Guid.NewGuid().ToString("D"), Guid.NewGuid().ToString("D"));
        _ = Should.Throw<ArgumentNullException>(() => basket.Replace(selection, null!, 0, now));
        _ = Should.Throw<ArgumentNullException>(() => Order.Create(
            Guid.NewGuid().ToString("D"),
            Guid.NewGuid().ToString("D"),
            Guid.NewGuid(),
            Guid.NewGuid(),
            selection,
            Tier.Shared,
            ProductFamilyId.Create("postgresql").Value,
            null!,
            "{}",
            now));
    }

    /// <summary>An equivalent license outcome redelivery never bumps the public revision.</summary>
    [Fact]
    public void EquivalentLicenseOutcomeRedeliveryIsNoOp()
    {
        var now = DateTimeOffset.Parse("2026-12-08T00:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
        var order = Order.Create(
            Guid.NewGuid().ToString("D"),
            Guid.NewGuid().ToString("D"),
            Guid.NewGuid(),
            Guid.NewGuid(),
            new BasketSelection("shared", []),
            Tier.Shared,
            ProductFamilyId.Create("postgresql").Value,
            Money.Create(1_000, "USD").Value,
            "{}",
            now);
        var subscriptionId = order.SubscriptionId;
        var expiry = now.AddMonths(1);

        order.ApplyLicenseOutcome(
            0,
            subscriptionId,
            LicenseState.Active,
            licenseRevision: 7,
            keyId: "k1",
            expiresAt: expiry,
            now).ShouldBeTrue();
        var revision = order.Revision;
        var updatedAt = order.UpdatedOn;

        order.ApplyLicenseOutcome(
            0,
            subscriptionId,
            LicenseState.Active,
            licenseRevision: 7,
            keyId: "k1",
            expiresAt: expiry,
            now.AddMinutes(5)).ShouldBeFalse();

        order.Revision.ShouldBe(revision);
        order.UpdatedOn.ShouldBe(updatedAt);
    }

    /// <summary>An expired checkout refresh clears stale payment details, and an identical replay changes nothing.</summary>
    [Fact]
    public void RepeatedExpiredCheckoutRefreshIsNoOp()
    {
        var now = DateTimeOffset.Parse("2026-12-08T00:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
        var order = Order.Create(
            Guid.NewGuid().ToString("D"),
            Guid.NewGuid().ToString("D"),
            Guid.NewGuid(),
            Guid.NewGuid(),
            new BasketSelection("shared", []),
            Tier.Shared,
            ProductFamilyId.Create("postgresql").Value,
            Money.Create(1_000, "USD").Value,
            "{}",
            now);
        var leaseToken = Guid.NewGuid();
        const string sessionId = "cs_test_checkout";
        const string checkoutUrl = "https://checkout.example.com/session";
        const string mode = "test";
        const string accountId = "acct_checkout";
        var expiresAt = now.AddMinutes(30);
        var refreshAt = expiresAt.AddMinutes(1);

        order.TryBeginCheckoutLease(leaseToken, now.AddMinutes(1), now).ShouldBeTrue();
        order.ApplyCheckoutSession(leaseToken, sessionId, checkoutUrl, expiresAt, mode, accountId, now)
            .IsError.ShouldBeFalse();
        string.Equals(order.CheckoutUrl, checkoutUrl, StringComparison.Ordinal).ShouldBeTrue();
        order.CheckoutExpiresAt.ShouldBe(expiresAt);
        order.UpdatedOn.ShouldBe(now);
        var revision = order.Revision;

        order.RefreshCheckoutSession(sessionId, checkoutUrl: null, expiresAt: null, mode, accountId, refreshAt)
            .IsError.ShouldBeFalse();
        order.CheckoutUrl.ShouldBeNull();
        order.CheckoutExpiresAt.ShouldBeNull();
        order.Revision.ShouldBeGreaterThan(revision);
        order.UpdatedOn.ShouldBe(refreshAt);
        var refreshedRevision = order.Revision;

        order.RefreshCheckoutSession(sessionId, checkoutUrl: null, expiresAt: null, mode, accountId, refreshAt.AddMinutes(1))
            .IsError.ShouldBeFalse();
        string.Equals(order.CheckoutProviderSessionId, sessionId, StringComparison.Ordinal).ShouldBeTrue();
        string.Equals(order.CheckoutProviderMode, mode, StringComparison.Ordinal).ShouldBeTrue();
        string.Equals(order.ProviderAccountId, accountId, StringComparison.Ordinal).ShouldBeTrue();
        order.CheckoutUrl.ShouldBeNull();
        order.CheckoutExpiresAt.ShouldBeNull();
        order.Revision.ShouldBe(refreshedRevision);
        order.UpdatedOn.ShouldBe(refreshAt);
    }

    /// <summary>Retries after the first attempt never extend the provider idempotency retention.</summary>
    [Fact]
    public void CheckoutAmbiguityUsesFirstAttemptNotLatestRetry()
    {
        var now = DateTimeOffset.Parse("2026-12-08T00:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
        var order = Order.Create(
            Guid.NewGuid().ToString("D"),
            Guid.NewGuid().ToString("D"),
            Guid.NewGuid(),
            Guid.NewGuid(),
            new BasketSelection("shared", []),
            Tier.Shared,
            ProductFamilyId.Create("postgresql").Value,
            Money.Create(1_000, "USD").Value,
            "{}",
            now);

        order.BeginCheckoutAttempt(now);
        order.CheckoutCreateDeadline.ShouldBe(now.AddHours(Order.DefaultCheckoutAmbiguityHours));
        order.BeginCheckoutAttempt(now.AddHours(23));

        // The durable cutoff fixed by the first attempt is never extended by a
        // later retry.
        order.CheckoutCreateDeadline.ShouldBe(now.AddHours(Order.DefaultCheckoutAmbiguityHours));
        order.IsCheckoutAmbiguityExpiredAt(now.AddHours(23).AddMinutes(59)).ShouldBeFalse();
        order.IsCheckoutAmbiguityExpiredAt(now.AddHours(25)).ShouldBeTrue();
        order.FirstCheckoutAttemptAt.ShouldBe(now);
    }

    /// <summary>Once lookup-only recovery begins, no later ambiguity setting can reopen the create path.</summary>
    [Fact]
    public void LookupOnlyRecoveryIsIrreversible()
    {
        var now = DateTimeOffset.Parse("2026-12-08T00:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
        var order = Order.Create(
            Guid.NewGuid().ToString("D"),
            Guid.NewGuid().ToString("D"),
            Guid.NewGuid(),
            Guid.NewGuid(),
            new BasketSelection("shared", []),
            Tier.Shared,
            ProductFamilyId.Create("postgresql").Value,
            Money.Create(1_000, "USD").Value,
            "{}",
            now);

        order.BeginCheckoutAttempt(now);
        order.CheckoutCreateDeadline.ShouldBe(now.AddHours(Order.DefaultCheckoutAmbiguityHours));

        order.TryBeginCheckoutRecovery(now).ShouldBeTrue();
        order.CheckoutLookupOnlyAt.ShouldBe(now);

        order.CanCheckoutAt(now.AddHours(1)).ShouldBeFalse();
        order.CanRecoverCheckoutAt(now.AddHours(1)).ShouldBeTrue();
    }
}
