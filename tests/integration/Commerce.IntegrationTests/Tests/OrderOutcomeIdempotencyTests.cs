using Shouldly;
using Teck.Cloud.Commerce.Orders.Domain.Aggregates.Baskets;
using Teck.Cloud.Commerce.Orders.Domain.Aggregates.Orders;
using Teck.Cloud.Commerce.Orders.Domain.Common;
using Xunit;

namespace Commerce.IntegrationTests.Tests;

/// <summary>Order outcome idempotency independent of the transport envelope.</summary>
public sealed class OrderOutcomeIdempotencyTests
{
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
}
