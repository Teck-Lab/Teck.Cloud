using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NSubstitute;
using SharedKernel.Core.MultiTenancy;
using Shouldly;
using Teck.Cloud.Commerce.Contracts;
using Teck.Cloud.Commerce.Orders.Application.Catalog;
using Teck.Cloud.Commerce.Orders.Application.Orders.Entitlements;
using Teck.Cloud.Commerce.Orders.Application.Orders.Identity;
using Teck.Cloud.Commerce.Orders.Application.Orders.Ports;
using Teck.Cloud.Commerce.Orders.Application.Orders.Settings;
using Teck.Cloud.Commerce.Orders.Domain.Aggregates.Baskets;
using Teck.Cloud.Commerce.Orders.Domain.Common;
using Teck.Cloud.Commerce.Orders.Infrastructure.Database;
using Teck.Cloud.Commerce.Orders.Infrastructure.Work;
using Xunit;

namespace Orders.IntegrationTests;

/// <summary>Exercises catalog classification, captured order identity and legacy provenance rules through real Orders HTTP.</summary>
/// <param name="fixture">The isolated Orders host and disposable dependencies.</param>
public sealed class OrdersProductIdentityTests(OrdersHarnessFixture fixture) : IClassFixture<OrdersHarnessFixture>
{
    private const string TenantOrdersQuery = "?limit=100";

    private const string JsonCatalogWithEmptyAddOns = """{"CommerceOrders":{"Catalog":{"Currency":"USD","Offers":[{"OfferId":"postgres-shared-monthly","ProductFamilyId":"postgresql","Tier":"shared","DisplayName":"PostgreSQL shared monthly","AmountMinor":"1000","AddOns":[]},{"OfferId":"postgres-dedicated-monthly","ProductFamilyId":"postgresql","Tier":"dedicated","DisplayName":"PostgreSQL dedicated monthly","AmountMinor":"3000","AddOns":[]}]}}}""";

    private const string JsonCatalogWithEmptyOffers = """{"CommerceOrders":{"Catalog":{"Currency":"USD","Offers":[]}}}""";

    /// <summary>Generated registrations resolve on the real host with singleton identity, scoped separation and tenant routing.</summary>
    /// <returns>The registration and scope assertion task.</returns>
    [Fact]
    public async Task GeneratedRegistrationsResolveExpectedScopesAndTenantContexts()
    {
        var ct = TestContext.Current.CancellationToken;
        var harness = fixture.Harness;
        var root = harness.Orders.Application.Services;
        var snapshot = root.GetRequiredService<CatalogSnapshot>();
        var catalog = root.GetRequiredService<CatalogService>();
        var history = root.GetRequiredService<OrderProductFamilyHistory>();
        var cursor = root.GetRequiredService<IOrderCursorCodec>();
        root.GetServices<CatalogService>().Count().ShouldBe(1);
        root.GetServices<OrderProductFamilyHistory>().Count().ShouldBe(1);
        root.GetServices<IOrderCursorCodec>().Count().ShouldBe(1);

        await using var scopeOne = root.CreateAsyncScope();
        var tenantOne = harness.Keycloak.TenantOneId.ToString("D");
        var tenantTwo = harness.Keycloak.TenantTwoId.ToString("D");
        scopeOne.ServiceProvider.GetRequiredService<OperationContext>().Initialize(DataScope.ForTenant(tenantOne));
        await using var scopeTwo = root.CreateAsyncScope();
        scopeTwo.ServiceProvider.GetRequiredService<OperationContext>().Initialize(DataScope.ForTenant(tenantTwo));

        scopeOne.ServiceProvider.GetRequiredService<CatalogSnapshot>().ShouldBeSameAs(snapshot);
        scopeTwo.ServiceProvider.GetRequiredService<CatalogSnapshot>().ShouldBeSameAs(snapshot);
        scopeOne.ServiceProvider.GetRequiredService<CatalogService>().ShouldBeSameAs(catalog);
        scopeTwo.ServiceProvider.GetRequiredService<OrderProductFamilyHistory>().ShouldBeSameAs(history);
        scopeOne.ServiceProvider.GetRequiredService<IOrderCursorCodec>().ShouldBeSameAs(cursor);

        AssertScopedIsolation<OrderWorkStore>(scopeOne.ServiceProvider, scopeTwo.ServiceProvider);
        AssertScopedIsolation<ReconciliationJobStore>(scopeOne.ServiceProvider, scopeTwo.ServiceProvider);
        AssertScopedIsolation<ICheckoutIntentLock>(scopeOne.ServiceProvider, scopeTwo.ServiceProvider);
        AssertScopedIsolation<CommerceLicenseResolver>(scopeOne.ServiceProvider, scopeTwo.ServiceProvider);
        AssertScopedIsolation<OrdersWriteDbContext>(scopeOne.ServiceProvider, scopeTwo.ServiceProvider);
        AssertScopedIsolation<OrdersReadDbContext>(scopeOne.ServiceProvider, scopeTwo.ServiceProvider);
        scopeOne.ServiceProvider.GetRequiredService<OrdersWriteDbContext>().Scope.TenantId.ShouldBe(tenantOne);
        scopeTwo.ServiceProvider.GetRequiredService<OrdersWriteDbContext>().Scope.TenantId.ShouldBe(tenantTwo);
        scopeOne.ServiceProvider.GetRequiredService<OrdersReadDbContext>().Scope.TenantId.ShouldBe(tenantOne);
        scopeTwo.ServiceProvider.GetRequiredService<OrdersReadDbContext>().Scope.TenantId.ShouldBe(tenantTwo);
        ct.ThrowIfCancellationRequested();
    }

    /// <summary>Both base offers expose the configured family and only eligible tenants receive dedicated offers.</summary>
    /// <returns>The catalog classification assertion task.</returns>
    [Fact]
    public async Task CatalogExposesClassificationAndNegativeEligibility()
    {
        var ct = TestContext.Current.CancellationToken;
        var harness = fixture.Harness;
        using var http = harness.Http();
        var tenantOne = await harness.CustomerTokenAsync(harness.Keycloak.CustomerA, ct).ConfigureAwait(true);
        var tenantTwo = await harness.CustomerTokenAsync(harness.Keycloak.CustomerC, ct).ConfigureAwait(true);

        var eligible = await OrdersFlow.CatalogAsync(http, tenantOne, ct).ConfigureAwait(true);
        var offers = eligible["offers"]!.AsArray();
        offers.Count.ShouldBe(2);
        var shared = offers.Single(offer => string.Equals((string?)offer!["offerId"], CommerceTestConfiguration.SharedOfferId, StringComparison.Ordinal))!;
        AssertOffer(shared, CommerceTestConfiguration.SharedOfferId, "shared", 1_000L);
        shared["addOns"]!.AsArray().ShouldBeEmpty();
        var dedicated = offers.Single(offer => string.Equals((string?)offer!["offerId"], CommerceTestConfiguration.DedicatedOfferId, StringComparison.Ordinal))!;
        AssertOffer(dedicated, CommerceTestConfiguration.DedicatedOfferId, "dedicated", 3_000L);

        // This Orders harness provisions no placement standby, so the replica add-on is not advertised.
        dedicated["addOns"]!.AsArray().ShouldBeEmpty();

        var limited = await OrdersFlow.CatalogAsync(http, tenantTwo, ct).ConfigureAwait(true);
        var onlyShared = limited["offers"]!.AsArray().ShouldHaveSingleItem()!;
        AssertOffer(onlyShared, CommerceTestConfiguration.SharedOfferId, "shared", 1_000L);
        onlyShared["addOns"]!.AsArray().ShouldBeEmpty();

        var basket = await http.GetAsync("/v1/commerce/basket", tenantTwo, ct).ConfigureAwait(true);
        basket.Status.ShouldBe(HttpStatusCode.OK, basket.Body);
        var revision = basket.Json()["revision"]!.GetValue<uint>();
        var rejected = await http.PutAsync(
            "/v1/commerce/basket",
            tenantTwo,
            new JsonObject
            {
                ["expectedRevision"] = revision,
                ["selection"] = new JsonObject
                {
                    ["offerId"] = CommerceTestConfiguration.DedicatedOfferId,
                    ["addOnCodes"] = new JsonArray(),
                },
            },
            ct).ConfigureAwait(true);
        rejected.Status.ShouldBe(HttpStatusCode.UnprocessableEntity, rejected.Body);
        rejected.Code().ShouldBe(CommerceErrorCodes.UnsupportedOption);
    }

    /// <summary>A fresh order saves the family and exposes the saved offer and family on every customer and staff surface.</summary>
    /// <returns>The persistence and replay assertion task.</returns>
    [Fact]
    public async Task FreshOrderPersistsCapturedIdentityAcrossAllSurfaces()
    {
        var ct = TestContext.Current.CancellationToken;
        var harness = fixture.Harness;
        await harness.RestartOrdersAsync(harness.Arguments(), ct).ConfigureAwait(true);
        using var http = harness.Http();
        var account = harness.Keycloak.CustomerA;
        var customer = await harness.CustomerTokenAsync(account, ct).ConfigureAwait(true);
        var admin = await harness.AdminTokenAsync(harness.Keycloak.StaffFull, ct).ConfigureAwait(true);
        var checkout = await OrdersFlow.CreatePayableOrderAsync(
            harness,
            http,
            customer,
            CommerceTestConfiguration.SharedOfferId,
            [],
            ct).ConfigureAwait(true);

        AssertOrderIdentity(checkout.Order, CommerceTestConfiguration.SharedOfferId, CommerceTestConfiguration.FixtureProductFamilyId);
        const string OrderFactsSql =
            "SELECT jsonb_build_object(" +
            "'offerId', \"OfferId\", " +
            "'productFamilyId', \"ProductFamilyId\", " +
            "'tier', \"Tier\", " +
            "'total', \"TotalAmountMinor\", " +
            "'currency', \"Currency\", " +
            "'addOns', \"AddOnCodesCsv\", " +
            "'catalogSnapshot', \"CatalogPriceSnapshot\", " +
            "'providerKey', \"ProviderIdempotencyKey\")::text " +
            "FROM orders.\"Orders\" WHERE \"Id\" = $1";
        var factsBefore = (await Db.TextAsync(harness.Postgres.Orders.ConnectionString, OrderFactsSql, ct, checkout.OrderId).ConfigureAwait(true)).ShouldNotBeNull();
        factsBefore.ShouldContain("\"offerId\": \"postgres-shared-monthly\"");
        factsBefore.ShouldContain("\"productFamilyId\": \"postgresql\"");
        factsBefore.ShouldContain("\"tier\": 1");
        factsBefore.ShouldContain("\"total\": 1000");
        factsBefore.ShouldContain("\"currency\": \"USD\"");

        var replay = await AssertAllIdentitySurfacesAsync(
            harness,
            http,
            account,
            customer,
            admin,
            checkout.OrderId,
            checkout.IdempotencyKey,
            checkout.BasketRevision,
            CommerceTestConfiguration.SharedOfferId,
            CommerceTestConfiguration.FixtureProductFamilyId,
            ct).ConfigureAwait(true);
        replay.Status.ShouldBe(HttpStatusCode.Created, replay.Body);
        (await Db.TextAsync(harness.Postgres.Orders.ConnectionString, OrderFactsSql, ct, checkout.OrderId).ConfigureAwait(true)).ShouldBe(factsBefore);
    }

#pragma warning disable MA0051 // The ordered catalog change, replay, billing, and retirement assertions read as one proof.
    /// <summary>A changed or retired catalog preserves saved order facts, replay, and outstanding billing price identity.</summary>
    /// <returns>The catalog-change assertion task.</returns>
    [Fact]
    public async Task RetiredOfferPreservesSavedFactsReplayAndOutstandingBilling()
    {
        var ct = TestContext.Current.CancellationToken;
        var harness = fixture.Harness;
        var standard = harness.Arguments();
        try
        {
            harness.HoldProviderWork();
            await harness.RestartOrdersAsync(standard, ct).ConfigureAwait(true);
            using var http = harness.Http();
            var account = harness.Keycloak.CustomerA;
            var otherAccount = harness.Keycloak.CustomerB;
            var customer = await harness.CustomerTokenAsync(account, ct).ConfigureAwait(true);
            var otherCustomer = await harness.CustomerTokenAsync(otherAccount, ct).ConfigureAwait(true);
            var admin = await harness.AdminTokenAsync(harness.Keycloak.StaffFull, ct).ConfigureAwait(true);

            var basket = await OrdersFlow.PutBasketAsync(http, customer, CommerceTestConfiguration.DedicatedOfferId, [], ct).ConfigureAwait(true);
            var key = Guid.NewGuid().ToString("D");
            var created = await http.PostAsync(
                "/v1/commerce/orders",
                customer,
                new JsonObject { ["basketRevision"] = basket.Revision },
                ct,
                new Dictionary<string, string>(StringComparer.Ordinal) { ["Idempotency-Key"] = key }).ConfigureAwait(true);
            created.Status.ShouldBe(HttpStatusCode.Created, created.Body);
            var order = created.Json()["order"]!.AsObject();
            AssertOrderIdentity(order, CommerceTestConfiguration.DedicatedOfferId, CommerceTestConfiguration.FixtureProductFamilyId);
            order["tier"]!.GetValue<string>().ShouldBe("dedicated");
            order["total"]!["amountMinor"]!.GetValue<long>().ShouldBe(3_000L);
            order["addOnCodes"]!.AsArray().ShouldBeEmpty();
            var orderId = Guid.Parse(order["orderId"]!.GetValue<string>());
            const string FactsSql =
                "SELECT concat_ws('|', " +
                "\"OfferId\", " +
                "COALESCE(\"ProductFamilyId\", '<null>'), " +
                "\"Tier\"::text, " +
                "\"TotalAmountMinor\"::text, " +
                "\"Currency\", " +
                "\"AddOnCodesCsv\", " +
                "\"CatalogPriceSnapshot\", " +
                "\"ProviderIdempotencyKey\", " +
                "\"SubscriptionId\"::text) " +
                "FROM orders.\"Orders\" WHERE \"Id\" = $1";
            var factsBefore = (await Db.TextAsync(harness.Postgres.Orders.ConnectionString, FactsSql, ct, orderId).ConfigureAwait(true)).ShouldNotBeNull();

            // A saved basket selection can outlive the retired offer without rewriting its stored selection.
            var savedBasket = await OrdersFlow.PutBasketAsync(http, otherCustomer, CommerceTestConfiguration.DedicatedOfferId, [], ct).ConfigureAwait(true);

            // The fixture fence holds provider work so the first replay observes the pre-provider state.
            (await Db.ScalarAsync(
                harness.Postgres.Orders.ConnectionString,
                "SELECT count(*) FROM orders.\"ReconciliationJobs\" WHERE \"OrderId\" = $1 AND \"LeaseToken\" IS NOT NULL",
                ct,
                orderId).ConfigureAwait(true)).ShouldBe(0, "provider work must not claim the order before the pre-provider replay");
            OrdersFlow.TryProviderState(harness, orderId).ShouldBeNull();
            var replayBeforeProvider = await http.PostAsync(
                "/v1/commerce/orders",
                customer,
                new JsonObject { ["basketRevision"] = basket.Revision },
                ct,
                new Dictionary<string, string>(StringComparer.Ordinal) { ["Idempotency-Key"] = key }).ConfigureAwait(true);
            replayBeforeProvider.Status.ShouldBe(HttpStatusCode.Created, replayBeforeProvider.Body);
            AssertOrderIdentity(replayBeforeProvider.Json()["order"]!.AsObject(), CommerceTestConfiguration.DedicatedOfferId, CommerceTestConfiguration.FixtureProductFamilyId);
            replayBeforeProvider.Json()["checkoutUrl"].ShouldBeNull();

            var retired = standard
                .Where(static arg => !arg.StartsWith("--CommerceOrders:Catalog:", StringComparison.Ordinal))
                .Concat(
                [
                    "--CommerceOrders:Catalog:Currency=USD",
                    "--CommerceOrders:Catalog:Offers:0:OfferId=" + CommerceTestConfiguration.SharedOfferId,
                    "--CommerceOrders:Catalog:Offers:0:ProductFamilyId=" + CommerceTestConfiguration.FixtureProductFamilyId,
                    "--CommerceOrders:Catalog:Offers:0:Tier=shared",
                    "--CommerceOrders:Catalog:Offers:0:DisplayName=Renamed shared PostgreSQL",
                    "--CommerceOrders:Catalog:Offers:0:AmountMinor=1500",
                    "--CommerceOrders:ProviderWork:ScanIntervalSeconds=1",
                ])
                .ToArray();
            await harness.RestartOrdersAsync(retired, ct).ConfigureAwait(true);
            harness.Orders.Application.Configuration["CommerceOrders:Stripe:PriceIds:" + CommerceTestConfiguration.DedicatedOfferId]
                .ShouldNotBeNullOrWhiteSpace("provider price identity must remain available after retirement");

            var catalog = await OrdersFlow.CatalogAsync(http, customer, ct).ConfigureAwait(true);
            var available = catalog["offers"]!.AsArray().ShouldHaveSingleItem()!;
            AssertOffer(available, CommerceTestConfiguration.SharedOfferId, "shared", 1_500L);
            available["displayName"]!.GetValue<string>().ShouldBe("Renamed shared PostgreSQL");

            var replayAfterRetirement = await AssertAllIdentitySurfacesAsync(
                harness,
                http,
                account,
                customer,
                admin,
                orderId,
                key,
                basket.Revision,
                CommerceTestConfiguration.DedicatedOfferId,
                CommerceTestConfiguration.FixtureProductFamilyId,
                ct).ConfigureAwait(true);
            replayAfterRetirement.Status.ShouldBe(HttpStatusCode.Created, replayAfterRetirement.Body);

            // Release provider work only after the pre-provider replays; the retired catalog keeps its price mapping.
            harness.ReleaseProviderWork();
            var boundSession = await OrdersFlow.AwaitBoundProviderSessionAsync(harness, orderId, ct).ConfigureAwait(true);
            boundSession.ShouldNotBeNullOrWhiteSpace();
            OrdersFlow.TryProviderState(harness, orderId)!.AmountMinor.ShouldBe(3_000L);
            var replayAfterBinding = await http.PostAsync(
                "/v1/commerce/orders",
                customer,
                new JsonObject { ["basketRevision"] = basket.Revision },
                ct,
                new Dictionary<string, string>(StringComparer.Ordinal) { ["Idempotency-Key"] = key }).ConfigureAwait(true);
            replayAfterBinding.Status.ShouldBe(HttpStatusCode.Created, replayAfterBinding.Body);
            AssertOrderIdentity(replayAfterBinding.Json()["order"]!.AsObject(), CommerceTestConfiguration.DedicatedOfferId, CommerceTestConfiguration.FixtureProductFamilyId);
            _ = replayAfterBinding.Json()["checkoutUrl"].ShouldNotBeNull();
            (await Db.TextAsync(harness.Postgres.Orders.ConnectionString, FactsSql, ct, orderId).ConfigureAwait(true)).ShouldBe(factsBefore);

            // A fresh checkout of the saved retired selection is a transition rejection, not an unsupported input.
            var freshCheckout = await http.PostAsync(
                "/v1/commerce/orders",
                otherCustomer,
                new JsonObject { ["basketRevision"] = savedBasket.Revision },
                ct,
                new Dictionary<string, string>(StringComparer.Ordinal) { ["Idempotency-Key"] = Guid.NewGuid().ToString("D") }).ConfigureAwait(true);
            freshCheckout.Status.ShouldBe(HttpStatusCode.Conflict, freshCheckout.Body);
            freshCheckout.Code().ShouldBe(CommerceErrorCodes.InvalidTransition);
            var otherBasket = await http.GetAsync("/v1/commerce/basket", otherCustomer, ct).ConfigureAwait(true);
            otherBasket.Status.ShouldBe(HttpStatusCode.OK, otherBasket.Body);
            var rejectedSelection = await http.PutAsync(
                "/v1/commerce/basket",
                otherCustomer,
                new JsonObject
                {
                    ["expectedRevision"] = otherBasket.Json()["revision"]!.GetValue<uint>(),
                    ["selection"] = new JsonObject
                    {
                        ["offerId"] = CommerceTestConfiguration.DedicatedOfferId,
                        ["addOnCodes"] = new JsonArray(),
                    },
                },
                ct).ConfigureAwait(true);
            rejectedSelection.Status.ShouldBe(HttpStatusCode.UnprocessableEntity, rejectedSelection.Body);
            rejectedSelection.Code().ShouldBe(CommerceErrorCodes.UnsupportedOption);
        }
        finally
        {
            harness.ReleaseProviderWork();
            using var restore = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            await harness.RestartOrdersAsync(harness.Arguments(), restore.Token).ConfigureAwait(true);
        }
    }
#pragma warning restore MA0051

#pragma warning disable MA0051 // The ordered provenance boundary and conflict assertions read as one proof.
    /// <summary>Legacy family resolution uses only saved facts or exact, unambiguous, time-bounded provenance.</summary>
    /// <returns>The historical mapping assertion task.</returns>
    [Fact]
    public async Task LegacyFamilyResolutionRequiresExactUnambiguousHistoricalEvidence()
    {
        var ct = TestContext.Current.CancellationToken;
        var harness = fixture.Harness;
        var standard = harness.Arguments();
        try
        {
            await harness.RestartOrdersAsync([.. standard, "--CommerceOrders:ProviderWork:ScanIntervalSeconds=3600"], ct).ConfigureAwait(true);
            using var http = harness.Http();
            var account = harness.Keycloak.CustomerA;
            var customer = await harness.CustomerTokenAsync(account, ct).ConfigureAwait(true);
            var admin = await harness.AdminTokenAsync(harness.Keycloak.StaffFull, ct).ConfigureAwait(true);
            var basket = await OrdersFlow.PutBasketAsync(http, customer, CommerceTestConfiguration.SharedOfferId, [], ct).ConfigureAwait(true);
            var key = Guid.NewGuid().ToString("D");
            var created = await http.PostAsync(
                "/v1/commerce/orders",
                customer,
                new JsonObject { ["basketRevision"] = basket.Revision },
                ct,
                new Dictionary<string, string>(StringComparer.Ordinal) { ["Idempotency-Key"] = key }).ConfigureAwait(true);
            created.Status.ShouldBe(HttpStatusCode.Created, created.Body);
            var orderId = created.Json()["order"]!["orderId"]!.GetValue<Guid>();

            // Same fixture offer id without a selected map proves no implicit production fallback.
            _ = await SetLegacyOrderAsync(
                harness,
                orderId,
                productFamilyId: null,
                offerId: CommerceTestConfiguration.SharedOfferId,
                tier: 1,
                createdAt: "2026-01-15T12:00:00Z",
                cancellationToken: ct).ConfigureAwait(true);
            _ = await AssertAllIdentitySurfacesAsync(
                harness,
                http,
                account,
                customer,
                admin,
                orderId,
                key,
                basket.Revision,
                CommerceTestConfiguration.SharedOfferId,
                expectedFamily: null,
                ct).ConfigureAwait(true);

            await harness.RestartOrdersWithArgumentsAsync(CommerceTestConfiguration.ProductFamilyHistoryArguments(), ct).ConfigureAwait(true);
            _ = await AssertAllIdentitySurfacesAsync(
                harness,
                http,
                account,
                customer,
                admin,
                orderId,
                key,
                basket.Revision,
                CommerceTestConfiguration.SharedOfferId,
                CommerceTestConfiguration.FixtureProductFamilyId,
                ct).ConfigureAwait(true);

            // The effective interval is half-open [EffectiveFrom, EffectiveTo).
            _ = await SetLegacyOrderAsync(
                harness,
                orderId,
                productFamilyId: null,
                offerId: CommerceTestConfiguration.SharedOfferId,
                tier: 1,
                createdAt: "2026-01-01T00:00:00Z",
                cancellationToken: ct).ConfigureAwait(true);
            _ = await AssertAllIdentitySurfacesAsync(
                harness,
                http,
                account,
                customer,
                admin,
                orderId,
                key,
                basket.Revision,
                CommerceTestConfiguration.SharedOfferId,
                CommerceTestConfiguration.FixtureProductFamilyId,
                ct).ConfigureAwait(true);
            _ = await SetLegacyOrderAsync(
                harness,
                orderId,
                productFamilyId: null,
                offerId: CommerceTestConfiguration.SharedOfferId,
                tier: 1,
                createdAt: "2026-02-01T00:00:00Z",
                cancellationToken: ct).ConfigureAwait(true);
            _ = await AssertAllIdentitySurfacesAsync(
                harness,
                http,
                account,
                customer,
                admin,
                orderId,
                key,
                basket.Revision,
                CommerceTestConfiguration.SharedOfferId,
                expectedFamily: null,
                ct).ConfigureAwait(true);

            // An unmatched offer/tier pair remains identifiable by its original offer id but has no family.
            _ = await SetLegacyOrderAsync(
                harness,
                orderId,
                productFamilyId: null,
                offerId: "legacy-unknown-offer",
                tier: 1,
                createdAt: "2026-01-15T12:00:00Z",
                cancellationToken: ct).ConfigureAwait(true);
            _ = await AssertAllIdentitySurfacesAsync(
                harness,
                http,
                account,
                customer,
                admin,
                orderId,
                key,
                basket.Revision,
                "legacy-unknown-offer",
                expectedFamily: null,
                ct).ConfigureAwait(true);

            // Both base fixture entries are exact matches, including the dedicated tier.
            _ = await SetLegacyOrderAsync(
                harness,
                orderId,
                productFamilyId: null,
                offerId: CommerceTestConfiguration.DedicatedOfferId,
                tier: 2,
                createdAt: "2026-01-15T12:00:00Z",
                cancellationToken: ct).ConfigureAwait(true);
            _ = await AssertAllIdentitySurfacesAsync(
                harness,
                http,
                account,
                customer,
                admin,
                orderId,
                key,
                basket.Revision,
                CommerceTestConfiguration.DedicatedOfferId,
                CommerceTestConfiguration.FixtureProductFamilyId,
                ct).ConfigureAwait(true);

            // Overlapping contradictory evidence omits the family; an interval with one agreeing match resolves it.
            var contradiction = CommerceTestConfiguration.ProductFamilyHistoryEntry(
                index: 2,
                CommerceTestConfiguration.SharedOfferId,
                "shared",
                "other-family",
                DateTimeOffset.Parse("2026-01-10T00:00:00Z", CultureInfo.InvariantCulture),
                DateTimeOffset.Parse("2026-01-20T00:00:00Z", CultureInfo.InvariantCulture),
                CommerceTestConfiguration.FixtureFamilySource);
            await harness.RestartOrdersWithArgumentsAsync(
                [.. CommerceTestConfiguration.ProductFamilyHistoryArguments(), .. contradiction],
                ct).ConfigureAwait(true);
            _ = await SetLegacyOrderAsync(
                harness,
                orderId,
                productFamilyId: null,
                offerId: CommerceTestConfiguration.SharedOfferId,
                tier: 1,
                createdAt: "2026-01-15T12:00:00Z",
                cancellationToken: ct).ConfigureAwait(true);
            _ = await AssertAllIdentitySurfacesAsync(
                harness,
                http,
                account,
                customer,
                admin,
                orderId,
                key,
                basket.Revision,
                CommerceTestConfiguration.SharedOfferId,
                expectedFamily: null,
                ct).ConfigureAwait(true);
            _ = await SetLegacyOrderAsync(
                harness,
                orderId,
                productFamilyId: null,
                offerId: CommerceTestConfiguration.SharedOfferId,
                tier: 1,
                createdAt: "2026-01-05T12:00:00Z",
                cancellationToken: ct).ConfigureAwait(true);
            _ = await AssertAllIdentitySurfacesAsync(
                harness,
                http,
                account,
                customer,
                admin,
                orderId,
                key,
                basket.Revision,
                CommerceTestConfiguration.SharedOfferId,
                CommerceTestConfiguration.FixtureProductFamilyId,
                ct).ConfigureAwait(true);

            // Saved values always win over historical evidence, even when the map conflicts.
            _ = await SetLegacyOrderAsync(
                harness,
                orderId,
                productFamilyId: "saved-family",
                offerId: CommerceTestConfiguration.SharedOfferId,
                tier: 1,
                createdAt: "2026-01-15T12:00:00Z",
                cancellationToken: ct).ConfigureAwait(true);
            _ = await AssertAllIdentitySurfacesAsync(
                harness,
                http,
                account,
                customer,
                admin,
                orderId,
                key,
                basket.Revision,
                CommerceTestConfiguration.SharedOfferId,
                "saved-family",
                ct).ConfigureAwait(true);
        }
        finally
        {
            using var restore = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            await harness.RestartOrdersAsync(harness.Arguments(), restore.Token).ConfigureAwait(true);
        }
    }
#pragma warning restore MA0051

    /// <summary>Missing, equal or reversed provenance bounds are rejected rather than widened implicitly.</summary>
    [Fact]
    public void InvalidProvenanceBoundsAreRejected()
    {
        var from = DateTimeOffset.Parse(CommerceTestConfiguration.FixtureFamilyEffectiveFrom, CultureInfo.InvariantCulture);
        var to = DateTimeOffset.Parse(CommerceTestConfiguration.FixtureFamilyEffectiveTo, CultureInfo.InvariantCulture);
        var cases = new (string Label, DateTimeOffset? EffectiveFrom, DateTimeOffset? EffectiveTo)[]
        {
            ("missing start", null, to),
            ("missing end", from, null),
            ("equal bounds", from, from),
            ("reversed bounds", to.AddDays(1), to),
        };

        foreach (var (label, effectiveFrom, effectiveTo) in cases)
        {
            var options = new OrderProductFamilyHistoryOptions
            {
                Version = CommerceTestConfiguration.FixtureFamilyMapVersion,
            };
            options.Entries.Add(new OrderProductFamilyHistoryEntryOptions
            {
                OfferId = CommerceTestConfiguration.SharedOfferId,
                Tier = Tier.Shared,
                ProductFamilyId = CommerceTestConfiguration.FixtureProductFamilyId,
                EffectiveFrom = effectiveFrom,
                EffectiveTo = effectiveTo,
                Source = CommerceTestConfiguration.FixtureFamilySource,
            });
            var result = new OrderProductFamilyHistoryOptionsValidation().Validate(name: null, options);
            result.Failed.ShouldBeTrue(label);
            var error = Should.Throw<InvalidOperationException>(() => new OrderProductFamilyHistory(Options.Create(options)));
            error.Message.ShouldContain("explicit EffectiveFrom < EffectiveTo", Case.Sensitive);
        }
    }

    /// <summary>An omitted provenance start fails host startup before any request is served.</summary>
    /// <returns>The startup validation assertion task.</returns>
    [Fact]
    public async Task MissingProvenanceStartFailsHostStartupBeforeServing()
    {
        var ct = TestContext.Current.CancellationToken;
        var harness = fixture.Harness;
        var missingStart = CommerceTestConfiguration.ProductFamilyHistoryArguments()
            .Where(static arg => !arg.StartsWith("--CommerceOrders:ProductFamilyHistory:Entries:0:EffectiveFrom=", StringComparison.Ordinal))
            .ToArray();
        try
        {
            var error = await Should.ThrowAsync<OptionsValidationException>(
                () => harness.RestartOrdersWithArgumentsAsync(missingStart, ct)).ConfigureAwait(true);
            error.Message.ShouldContain("explicit EffectiveFrom < EffectiveTo", Case.Sensitive);
        }
        finally
        {
            using var restore = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            await harness.RestartOrdersAsync(harness.Arguments(), restore.Token).ConfigureAwait(true);
        }
    }

    /// <summary>The product-family value matches the frozen opaque ASCII grammar and length boundary.</summary>
    [Fact]
    public void ProductFamilyIdFollowsFrozenGrammarBounds()
    {
        string[] valid =
        [
            "a",
            "postgresql",
            "postgresql-16",
            "future-family-001",
            new string('a', ProductFamilyId.MaxLength),
        ];
        foreach (var candidate in valid)
        {
            var family = ProductFamilyId.Create(candidate);
            family.IsError.ShouldBeFalse();
            family.Value.Value.ShouldBe(candidate);
            var duplicate = ProductFamilyId.Create(candidate);
            duplicate.IsError.ShouldBeFalse();
            duplicate.Value.ShouldBe(family.Value);
            duplicate.Value.GetHashCode().ShouldBe(family.Value.GetHashCode());
        }

        string?[] invalid =
        [
            null,
            string.Empty,
            "1postgresql",
            "-postgresql",
            "PostgreSQL",
            "postgres_ql",
            "postgresql ",
            "postgresql\n",
            new string('a', ProductFamilyId.MaxLength + 1),
        ];
        foreach (var candidate in invalid)
        {
            ProductFamilyId.Create(candidate).IsError.ShouldBeTrue();
        }
    }

    /// <summary>Money accepts the documented minor-unit and currency bounds and rejects everything else.</summary>
    [Fact]
    public void MoneyEnforcesMinorUnitAndCurrencyBounds()
    {
        foreach (var currency in new[] { "USD", "EUR", "DKK" })
        {
            var minimum = Money.Create(1, currency);
            minimum.IsError.ShouldBeFalse();
            minimum.Value.AmountMinor.ShouldBe(1);
            minimum.Value.Currency.ShouldBe(currency);
        }

        var maximum = Money.Create(9_007_199_254_740_991L, "USD");
        maximum.IsError.ShouldBeFalse();
        maximum.Value.AmountMinor.ShouldBe(9_007_199_254_740_991L);

        (long Amount, string Currency)[] invalid =
        [
            (0, "USD"),
            (-1, "USD"),
            (9_007_199_254_740_992L, "USD"),
            (1_000, "usd"),
            (1_000, "US"),
            (1_000, "USDT"),
            (1_000, string.Empty),
        ];
        foreach (var (amount, currency) in invalid)
        {
            Money.Create(amount, currency).IsError.ShouldBeTrue();
        }
    }

    /// <summary>Catalog snapshot validation rejects missing or malformed typed values without echoing configured values.</summary>
    [Fact]
    public void CatalogSnapshotRejectsMissingOrInvalidConfiguration()
    {
        new CatalogOptions().Currency.ShouldBe("USD");
        CatalogSnapshot.Create(ValidCatalogOptions()).IsError.ShouldBeFalse();

        static void AssertRejected(string expectedReason, Action<CatalogOptions> mutate, string? forbidden = null)
        {
            var options = ValidCatalogOptions();
            mutate(options);
            var result = CatalogSnapshot.Create(options);
            result.IsError.ShouldBeTrue();
            var message = string.Join(' ', result.Errors.Select(static error => error.Description).ToArray());
            message.ShouldContain(expectedReason, Case.Sensitive);
            if (forbidden is not null)
            {
                message.ShouldNotContain(forbidden, Case.Sensitive);
            }
        }

        var overlong = new string('a', ProductFamilyId.MaxLength + 1);
        AssertRejected("Offers:0: OfferId must not be blank", options => options.Offers[0].OfferId = " ");
        AssertRejected("Offers:0: DisplayName must not be blank", options => options.Offers[0].DisplayName = string.Empty);
        AssertRejected("Offers:0: Tier must not be blank", options => options.Offers[0].Tier = " ");
        AssertRejected("Offers:0: ProductFamilyId is missing or invalid", options => options.Offers[0].ProductFamilyId = null);
        AssertRejected("Offers:0: ProductFamilyId is missing or invalid", options => options.Offers[0].ProductFamilyId = "PostgreSQL", "PostgreSQL");
        AssertRejected("Offers:0: ProductFamilyId is missing or invalid", options => options.Offers[0].ProductFamilyId = overlong, overlong);
        AssertRejected("Offers:0.AmountMinor must be a valid 64-bit integer", options => options.Offers[0].AmountMinor = null);
        AssertRejected("Offers:0.AmountMinor must be a valid 64-bit integer", options => options.Offers[0].AmountMinor = "not-a-number", "not-a-number");
        AssertRejected("Offers:0.AmountMinor must be a valid 64-bit integer", options => options.Offers[0].AmountMinor = "9223372036854775808", "9223372036854775808");
        AssertRejected("Offers:0: base price is invalid", options => options.Offers[0].AmountMinor = "0");
        AssertRejected("Offers:0: base price is invalid", options => options.Offers[0].AmountMinor = "9007199254740992");
        AssertRejected("Offers:1.AddOns:0: Code must not be blank", options => options.Offers[1].AddOns[0].Code = " ");
        AssertRejected("Offers:1.AddOns:0: DisplayName must not be blank", options => options.Offers[1].AddOns[0].DisplayName = string.Empty);
        AssertRejected("Offers:1.AddOns:0.AmountMinor must be a valid 64-bit integer", options => options.Offers[1].AddOns[0].AmountMinor = "not-a-number", "not-a-number");
        AssertRejected("Offers:1.AddOns:0.AmountMinor must be a valid 64-bit integer", options => options.Offers[1].AddOns[0].AmountMinor = "9223372036854775808", "9223372036854775808");
        AssertRejected("Offers:1.AddOns:0: price is invalid", options => options.Offers[1].AddOns[0].AmountMinor = "0");
        AssertRejected("Offers:0.AddOns:0.AmountMinor must be a valid 64-bit integer", options => options.Offers[0].AddOns.Add(new CatalogAddOnOptions { Code = "replicaReadAccess", DisplayName = "Replica", AmountMinor = "not-a-number" }), "not-a-number");
        AssertRejected("Offers:0.AddOns:0.AmountMinor must be a valid 64-bit integer", options => options.Offers[0].AddOns.Add(new CatalogAddOnOptions { Code = "replicaReadAccess", DisplayName = "Replica", AmountMinor = "9223372036854775808" }), "9223372036854775808");
        AssertRejected("Offers:0.AddOns:0: price is invalid", options => options.Offers[0].AddOns.Add(new CatalogAddOnOptions { Code = "replicaReadAccess", DisplayName = "Replica", AmountMinor = "0" }));
        AssertRejected("Currency must be", options => options.Currency = "usd", "usd");
        AssertRejected(
            "Offers:2.AmountMinor must be a valid 64-bit integer",
            options => options.Offers.Add(new CatalogOfferOptions
            {
                OfferId = "future-tier-malformed",
                ProductFamilyId = CommerceTestConfiguration.FixtureProductFamilyId,
                Tier = "experimental",
                DisplayName = "Unknown tier with malformed amount",
                AmountMinor = "not-a-number",
            }),
            "not-a-number");
        AssertRejected(
            "Offers:2: OfferId must not be blank",
            options => options.Offers.Add(new CatalogOfferOptions
            {
                OfferId = string.Empty,
                ProductFamilyId = CommerceTestConfiguration.FixtureProductFamilyId,
                Tier = "experimental",
                DisplayName = "Unknown tier with blank offer id",
                AmountMinor = "2500",
            }));
    }

    /// <summary>An unrecognized configured tier is skipped while valid offers remain available.</summary>
    [Fact]
    public void UnknownTierIsSkippedByValidationAndCatalog()
    {
        var options = ValidCatalogOptions();
        options.Offers.Add(new CatalogOfferOptions
        {
            OfferId = "future-tier-offer",
            ProductFamilyId = CommerceTestConfiguration.FixtureProductFamilyId,
            Tier = "experimental",
            DisplayName = "Future tier offer",
            AmountMinor = "2500",
        });
        var snapshot = CatalogSnapshot.Create(options);
        snapshot.IsError.ShouldBeFalse();

        var placement = Substitute.For<IPlacementProbe>();
        _ = placement.Registrations.Returns([]);
        var service = new CatalogService(snapshot.Value, placement);
        var offer = service.GetOffers(Guid.NewGuid().ToString("D")).ShouldHaveSingleItem();
        offer.OfferId.ShouldBe(CommerceTestConfiguration.SharedOfferId);
    }

    /// <summary>A resolved total beyond the money boundary is rejected instead of overflowing the snapshot.</summary>
    [Fact]
    public void CatalogResolutionRejectsTotalsBeyondMoneyBounds()
    {
        var tenantId = Guid.NewGuid();
        var placement = Substitute.For<IPlacementProbe>();
        _ = placement.Registrations.Returns(
        [
            new PlacementRegistration("dedicated-placement", "dedicated", ReplicaConfigured: true, tenantId),
        ]);
        var options = new CatalogOptions { Currency = "USD" };
        var offer = new CatalogOfferOptions
        {
            OfferId = "max-safe-offer",
            ProductFamilyId = CommerceTestConfiguration.FixtureProductFamilyId,
            Tier = "dedicated",
            DisplayName = "Maximum safe offer",
            AmountMinor = "9007199254740991",
        };
        offer.AddOns.Add(new CatalogAddOnOptions
        {
            Code = CommerceTestConfiguration.ReplicaAddOnCode,
            DisplayName = "Read replica access",
            AmountMinor = "1",
        });
        options.Offers.Add(offer);
        var snapshot = CatalogSnapshot.Create(options);
        snapshot.IsError.ShouldBeFalse();
        var service = new CatalogService(snapshot.Value, placement);
        var tenant = tenantId.ToString("D");
        var advertised = service.GetOffers(tenant).ShouldHaveSingleItem();
        advertised.ProductFamilyId.Value.ShouldBe(CommerceTestConfiguration.FixtureProductFamilyId);
        advertised.AddOns.ShouldHaveSingleItem().Price.AmountMinor.ShouldBe(1);

        var selection = BasketSelection.Create("max-safe-offer", [CommerceTestConfiguration.ReplicaAddOnCode]);
        selection.IsError.ShouldBeFalse();
        var resolved = service.Resolve(selection.Value, tenant);
        resolved.IsError.ShouldBeTrue();
        resolved.FirstError.Code.ShouldBe(CommerceErrorCodes.InvalidRequest);
    }

    /// <summary>An unknown tier is skipped by startup while valid offers, order reads and replay remain available.</summary>
    /// <returns>The unknown-tier compatibility assertion task.</returns>
    [Fact]
    public async Task UnknownTierConfigurationIsSkippedWithoutBlockingOffersReadsOrReplay()
    {
        var ct = TestContext.Current.CancellationToken;
        var harness = fixture.Harness;
        var standard = harness.Arguments();
        try
        {
            await harness.RestartOrdersAsync(standard, ct).ConfigureAwait(true);
            using var http = harness.Http();
            var account = harness.Keycloak.CustomerA;
            var customer = await harness.CustomerTokenAsync(account, ct).ConfigureAwait(true);
            var admin = await harness.AdminTokenAsync(harness.Keycloak.StaffFull, ct).ConfigureAwait(true);
            var basket = await OrdersFlow.PutBasketAsync(
                http,
                customer,
                CommerceTestConfiguration.SharedOfferId,
                [],
                ct).ConfigureAwait(true);
            var key = Guid.NewGuid().ToString("D");
            var created = await http.PostAsync(
                "/v1/commerce/orders",
                customer,
                new JsonObject { ["basketRevision"] = basket.Revision },
                ct,
                new Dictionary<string, string>(StringComparer.Ordinal) { ["Idempotency-Key"] = key }).ConfigureAwait(true);
            created.Status.ShouldBe(HttpStatusCode.Created, created.Body);
            var orderId = created.Json()["order"]!["orderId"]!.GetValue<Guid>();

            await harness.RestartOrdersAsync(UnknownTierConfigurationArguments(standard), ct).ConfigureAwait(true);

            var catalog = await OrdersFlow.CatalogAsync(http, customer, ct).ConfigureAwait(true);
            var offers = catalog["offers"]!.AsArray();
            offers.Count.ShouldBe(2);
            offers.Any(offer => string.Equals((string?)offer!["offerId"], "future-tier-offer", StringComparison.Ordinal)).ShouldBeFalse();

            await AssertUnknownTierSelectionRejectedAsync(http, customer, ct).ConfigureAwait(true);

            _ = await AssertAllIdentitySurfacesAsync(
                harness,
                http,
                account,
                customer,
                admin,
                orderId,
                key,
                basket.Revision,
                CommerceTestConfiguration.SharedOfferId,
                CommerceTestConfiguration.FixtureProductFamilyId,
                ct).ConfigureAwait(true);
        }
        finally
        {
            using var restore = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            await harness.RestartOrdersAsync(standard, restore.Token).ConfigureAwait(true);
        }
    }

    /// <summary>Invalid catalog configuration fails host startup before serving; prepared configuration still starts and preserves offers.</summary>
    /// <returns>The startup validation assertion task.</returns>
    [Fact]
    public async Task InvalidCatalogConfigurationFailsHostStartupBeforeServing()
    {
        var ct = TestContext.Current.CancellationToken;
        var harness = fixture.Harness;
        try
        {
            foreach (var (arguments, expectedReason, forbidden) in InvalidCatalogStartupCases(harness.Arguments()))
            {
                var error = await Should.ThrowAsync<InvalidOperationException>(
                    () => harness.RestartOrdersAsync(arguments, ct)).ConfigureAwait(true);
                error.Message.ShouldContain(expectedReason, Case.Sensitive);
                if (forbidden is not null)
                {
                    error.Message.ShouldNotContain(forbidden, Case.Sensitive);
                }
            }

            await AssertPreparedCatalogOffersAsync(harness, ct).ConfigureAwait(true);
        }
        finally
        {
            using var restore = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            await harness.RestartOrdersAsync(harness.Arguments(), restore.Token).ConfigureAwait(true);
        }
    }

    /// <summary>JSON empty-array catalog values start valid empty collections and preserve required-offer responses.</summary>
    /// <returns>The JSON-backed startup regression assertion task.</returns>
    [Fact]
    public async Task JsonEmptyCatalogCollectionsStartAndKeepRequiredOfferRules()
    {
        var ct = TestContext.Current.CancellationToken;
        var harness = fixture.Harness;
        var root = Directory.CreateTempSubdirectory("orders-json-catalog-");
        try
        {
            var settings = Path.Combine(root.FullName, "appsettings.Testing.json");
            var arguments = harness.Arguments()
                .Where(static argument => !argument.StartsWith("--CommerceOrders:Catalog:", StringComparison.Ordinal))
                .Append("--contentRoot=" + root.FullName)
                .ToArray();

            await File.WriteAllTextAsync(settings, JsonCatalogWithEmptyAddOns, ct).ConfigureAwait(true);
            await harness.RestartOrdersAsync(arguments, ct).ConfigureAwait(true);
            using var http = harness.Http();
            var customer = await harness.CustomerTokenAsync(harness.Keycloak.CustomerA, ct).ConfigureAwait(true);
            var catalog = await OrdersFlow.CatalogAsync(http, customer, ct).ConfigureAwait(true);
            var offers = catalog["offers"]!.AsArray();
            offers.Count.ShouldBe(2);
            var shared = offers.Single(offer =>
                string.Equals((string?)offer!["offerId"], CommerceTestConfiguration.SharedOfferId, StringComparison.Ordinal))!;
            AssertOffer(shared, CommerceTestConfiguration.SharedOfferId, "shared", 1_000L);
            shared["addOns"]!.AsArray().ShouldBeEmpty();
            var dedicated = offers.Single(offer =>
                string.Equals((string?)offer!["offerId"], CommerceTestConfiguration.DedicatedOfferId, StringComparison.Ordinal))!;
            AssertOffer(dedicated, CommerceTestConfiguration.DedicatedOfferId, "dedicated", 3_000L);
            dedicated["addOns"]!.AsArray().ShouldBeEmpty();

            await File.WriteAllTextAsync(settings, JsonCatalogWithEmptyOffers, ct).ConfigureAwait(true);
            await harness.RestartOrdersAsync(arguments, ct).ConfigureAwait(true);
            var unavailable = await http.GetAsync("/v1/commerce/catalog", customer, ct).ConfigureAwait(true);
            unavailable.Status.ShouldBe(HttpStatusCode.ServiceUnavailable, unavailable.Body);
            unavailable.Code().ShouldBe(CommerceErrorCodes.DependencyUnavailable);
            var staff = await harness.AdminTokenAsync(harness.Keycloak.StaffReadOnly, ct).ConfigureAwait(true);
            var staffCatalog = await http.GetAsync(
                "/v1/admin/commerce/tenants/" + harness.Keycloak.TenantOneId.ToString("D") + "/catalog",
                staff,
                ct).ConfigureAwait(true);
            staffCatalog.Status.ShouldBe(HttpStatusCode.ServiceUnavailable, staffCatalog.Body);
            staffCatalog.Code().ShouldBe(CommerceErrorCodes.DependencyUnavailable);
        }
        finally
        {
            using var restore = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            await harness.RestartOrdersAsync(harness.Arguments(), restore.Token).ConfigureAwait(true);
            root.Delete(recursive: true);
        }
    }

    private static (string[] Arguments, string ExpectedReason, string? Forbidden)[] InvalidCatalogStartupCases(string[] standard) =>
    [
        .. InvalidCatalogFamilyAndCurrencyCases(standard),
        .. InvalidCatalogFieldCases(standard),
        .. InvalidCatalogAmountCases(standard),
        .. MixedMalformedStartupCases(standard),
        .. RawMalformedCatalogShapeCases(standard),
    ];

    private static (string[] Arguments, string ExpectedReason, string? Forbidden)[] InvalidCatalogFamilyAndCurrencyCases(string[] standard)
    {
        var overlong = new string('a', ProductFamilyId.MaxLength + 1);
        return
        [
            (
                WithoutCatalogArgument("--CommerceOrders:Catalog:Offers:0:ProductFamilyId=postgresql", standard),
                "Offers:0: ProductFamilyId is missing or invalid",
                null),
            (
                ReplaceCatalogArgument(
                    "--CommerceOrders:Catalog:Offers:0:ProductFamilyId=postgresql",
                    "--CommerceOrders:Catalog:Offers:0:ProductFamilyId=PostgreSQL",
                    standard),
                "Offers:0: ProductFamilyId is missing or invalid",
                "PostgreSQL"),
            (
                ReplaceCatalogArgument(
                    "--CommerceOrders:Catalog:Offers:0:ProductFamilyId=postgresql",
                    "--CommerceOrders:Catalog:Offers:0:ProductFamilyId=" + overlong,
                    standard),
                "Offers:0: ProductFamilyId is missing or invalid",
                overlong),
            (
                ReplaceCatalogArgument(
                    "--CommerceOrders:Catalog:Currency=USD",
                    "--CommerceOrders:Catalog:Currency=usd",
                    standard),
                "CommerceOrders:Catalog:Currency must be",
                "usd"),
        ];
    }

    private static (string[] Arguments, string ExpectedReason, string? Forbidden)[] InvalidCatalogFieldCases(string[] standard) =>
    [
        (
            ReplaceCatalogArgument(
                "--CommerceOrders:Catalog:Offers:0:OfferId=" + CommerceTestConfiguration.SharedOfferId,
                "--CommerceOrders:Catalog:Offers:0:OfferId=",
                standard),
            "Offers:0: OfferId must not be blank",
            null),
        (
            ReplaceCatalogArgument(
                "--CommerceOrders:Catalog:Offers:0:DisplayName=PostgreSQL shared monthly",
                "--CommerceOrders:Catalog:Offers:0:DisplayName=",
                standard),
            "Offers:0: DisplayName must not be blank",
            null),
        (
            ReplaceCatalogArgument(
                "--CommerceOrders:Catalog:Offers:0:Tier=shared",
                "--CommerceOrders:Catalog:Offers:0:Tier=",
                standard),
            "Offers:0: Tier must not be blank",
            null),
        (
            ReplaceCatalogArgument(
                "--CommerceOrders:Catalog:Offers:1:AddOns:0:Code=" + CommerceTestConfiguration.ReplicaAddOnCode,
                "--CommerceOrders:Catalog:Offers:1:AddOns:0:Code=",
                standard),
            "Offers:1.AddOns:0: Code must not be blank",
            null),
        (
            ReplaceCatalogArgument(
                "--CommerceOrders:Catalog:Offers:1:AddOns:0:DisplayName=Read replica access",
                "--CommerceOrders:Catalog:Offers:1:AddOns:0:DisplayName=",
                standard),
            "Offers:1.AddOns:0: DisplayName must not be blank",
            null),
    ];

    private static (string[] Arguments, string ExpectedReason, string? Forbidden)[] InvalidCatalogAmountCases(string[] standard) =>
    [
        (
            ReplaceCatalogArgument(
                "--CommerceOrders:Catalog:Offers:0:AmountMinor=1000",
                "--CommerceOrders:Catalog:Offers:0:AmountMinor=0",
                standard),
            "Offers:0: base price is invalid",
            null),
        (
            ReplaceCatalogArgument(
                "--CommerceOrders:Catalog:Offers:0:AmountMinor=1000",
                "--CommerceOrders:Catalog:Offers:0:AmountMinor=not-a-number",
                standard),
            "Offers:0.AmountMinor must be a valid 64-bit integer",
            "not-a-number"),
        (
            ReplaceCatalogArgument(
                "--CommerceOrders:Catalog:Offers:0:AmountMinor=1000",
                "--CommerceOrders:Catalog:Offers:0:AmountMinor=9223372036854775808",
                standard),
            "Offers:0.AmountMinor must be a valid 64-bit integer",
            "9223372036854775808"),
        (
            ReplaceCatalogArgument(
                "--CommerceOrders:Catalog:Offers:1:AddOns:0:AmountMinor=500",
                "--CommerceOrders:Catalog:Offers:1:AddOns:0:AmountMinor=not-a-number",
                standard),
            "Offers:1.AddOns:0.AmountMinor must be a valid 64-bit integer",
            "not-a-number"),
        (
            ReplaceCatalogArgument(
                "--CommerceOrders:Catalog:Offers:1:AddOns:0:AmountMinor=500",
                "--CommerceOrders:Catalog:Offers:1:AddOns:0:AmountMinor=9223372036854775808",
                standard),
            "Offers:1.AddOns:0.AmountMinor must be a valid 64-bit integer",
            "9223372036854775808"),
        (
            ReplaceCatalogArgument(
                "--CommerceOrders:Catalog:Offers:1:AddOns:0:AmountMinor=500",
                "--CommerceOrders:Catalog:Offers:1:AddOns:0:AmountMinor=9007199254740992",
                standard),
            "Offers:1.AddOns:0: price is invalid",
            "9007199254740992"),
    ];

    private static string[] UnknownTierConfigurationArguments(string[] standard) =>
    [
        .. standard,
        "--CommerceOrders:Catalog:Offers:2:OfferId=future-tier-offer",
        "--CommerceOrders:Catalog:Offers:2:ProductFamilyId=" + CommerceTestConfiguration.FixtureProductFamilyId,
        "--CommerceOrders:Catalog:Offers:2:Tier=experimental",
        "--CommerceOrders:Catalog:Offers:2:DisplayName=Experimental tier offer",
        "--CommerceOrders:Catalog:Offers:2:AmountMinor=2500",
    ];

    private static (string[] Arguments, string ExpectedReason, string? Forbidden)[] RawMalformedCatalogShapeCases(string[] standard) =>
    [
        (
            [.. standard, "--CommerceOrders:Catalog:Offers:2=scalar-offer-raw-value-must-not-leak"],
            "CommerceOrders:Catalog:Offers:2 must be an object, not a scalar value.",
            "scalar-offer-raw-value-must-not-leak"),
        (
            [.. standard, "--CommerceOrders:Catalog:Offers:1:AddOns:2=scalar-addon-raw-value-must-not-leak"],
            "CommerceOrders:Catalog:Offers:1:AddOns:2 must be an object, not a scalar value.",
            "scalar-addon-raw-value-must-not-leak"),
        (
            [.. standard, "--CommerceOrders:Catalog:Offers:0:AddOns=scalar-addons-section-raw-value-must-not-leak"],
            "CommerceOrders:Catalog:Offers:0:AddOns must be a collection of objects, not a scalar value.",
            "scalar-addons-section-raw-value-must-not-leak"),
        (
            [.. standard, "--CommerceOrders:Catalog:Offers=scalar-offers-section-raw-value-must-not-leak"],
            "CommerceOrders:Catalog:Offers must be a collection of objects, not a scalar value.",
            "scalar-offers-section-raw-value-must-not-leak"),
    ];

    private static (string[] Arguments, string ExpectedReason, string? Forbidden)[] MixedMalformedStartupCases(string[] standard) =>
    [
        (
            [
                .. UnknownTierConfigurationArguments(standard)
                    .Where(static argument => !argument.StartsWith("--CommerceOrders:Catalog:Offers:2:AmountMinor=", StringComparison.Ordinal)),
                "--CommerceOrders:Catalog:Offers:2:AmountMinor=not-a-number",
            ],
            "Offers:2.AmountMinor must be a valid 64-bit integer",
            "not-a-number"),
        (
            [
                .. UnknownTierConfigurationArguments(standard),
                "--CommerceOrders:Catalog:Offers:2:AddOns:0:Code=",
                "--CommerceOrders:Catalog:Offers:2:AddOns:0:DisplayName=Malformed hidden add-on",
                "--CommerceOrders:Catalog:Offers:2:AddOns:0:AmountMinor=not-a-number",
            ],
            "Offers:2.AddOns:0: Code must not be blank",
            "not-a-number"),
    ];

    private static async Task AssertUnknownTierSelectionRejectedAsync(
        CommerceHttp http,
        HttpBearer customer,
        CancellationToken ct)
    {
        var current = await http.GetAsync("/v1/commerce/basket", customer, ct).ConfigureAwait(true);
        current.Status.ShouldBe(HttpStatusCode.OK, current.Body);
        var rejected = await http.PutAsync(
            "/v1/commerce/basket",
            customer,
            new JsonObject
            {
                ["expectedRevision"] = current.Json()["revision"]!.GetValue<uint>(),
                ["selection"] = new JsonObject
                {
                    ["offerId"] = "future-tier-offer",
                    ["addOnCodes"] = new JsonArray(),
                },
            },
            ct).ConfigureAwait(true);
        rejected.Status.ShouldBe(HttpStatusCode.UnprocessableEntity, rejected.Body);
        rejected.Code().ShouldBe(CommerceErrorCodes.UnsupportedOption);
    }

    private static async Task AssertPreparedCatalogOffersAsync(OrdersHarness harness, CancellationToken ct)
    {
        await harness.RestartOrdersAsync(harness.Arguments(), ct).ConfigureAwait(true);
        using var http = harness.Http();
        var customer = await harness.CustomerTokenAsync(harness.Keycloak.CustomerA, ct).ConfigureAwait(true);
        var catalog = await OrdersFlow.CatalogAsync(http, customer, ct).ConfigureAwait(true);
        var offers = catalog["offers"]!.AsArray();
        offers.Count.ShouldBe(2);
        var shared = offers.Single(offer =>
            string.Equals((string?)offer!["offerId"], CommerceTestConfiguration.SharedOfferId, StringComparison.Ordinal))!;
        AssertOffer(shared, CommerceTestConfiguration.SharedOfferId, "shared", 1_000L);
        var dedicated = offers.Single(offer =>
            string.Equals((string?)offer!["offerId"], CommerceTestConfiguration.DedicatedOfferId, StringComparison.Ordinal))!;
        AssertOffer(dedicated, CommerceTestConfiguration.DedicatedOfferId, "dedicated", 3_000L);
    }

    private static void AssertScopedIsolation<T>(IServiceProvider first, IServiceProvider second)
        where T : notnull
    {
        var one = first.GetRequiredService<T>();
        one.ShouldBeSameAs(first.GetRequiredService<T>());
        second.GetRequiredService<T>().ShouldNotBeSameAs(one);
        first.GetServices<T>().Count().ShouldBe(1);
    }

    private static CatalogOptions ValidCatalogOptions()
    {
        var options = new CatalogOptions { Currency = "USD" };
        options.Offers.Add(new CatalogOfferOptions
        {
            OfferId = CommerceTestConfiguration.SharedOfferId,
            ProductFamilyId = CommerceTestConfiguration.FixtureProductFamilyId,
            Tier = "shared",
            DisplayName = "PostgreSQL shared monthly",
            AmountMinor = "1000",
        });
        var dedicated = new CatalogOfferOptions
        {
            OfferId = CommerceTestConfiguration.DedicatedOfferId,
            ProductFamilyId = CommerceTestConfiguration.FixtureProductFamilyId,
            Tier = "dedicated",
            DisplayName = "PostgreSQL dedicated monthly",
            AmountMinor = "3000",
        };
        dedicated.AddOns.Add(new CatalogAddOnOptions
        {
            Code = CommerceTestConfiguration.ReplicaAddOnCode,
            DisplayName = "Read replica access",
            AmountMinor = "500",
        });
        options.Offers.Add(dedicated);
        return options;
    }

    private static string[] WithoutCatalogArgument(string argument, string[] arguments) =>
        [.. arguments.Where(candidate => !string.Equals(candidate, argument, StringComparison.Ordinal))];

    private static string[] ReplaceCatalogArgument(string from, string to, string[] arguments) =>
        [.. arguments.Select(candidate => string.Equals(candidate, from, StringComparison.Ordinal) ? to : candidate)];

    private static void AssertOffer(JsonNode offer, string offerId, string tier, long amountMinor)
    {
        offer["offerId"]!.GetValue<string>().ShouldBe(offerId);
        offer["productFamilyId"]!.GetValue<string>().ShouldBe(CommerceTestConfiguration.FixtureProductFamilyId);
        offer["tier"]!.GetValue<string>().ShouldBe(tier);
        offer["basePrice"]!["amountMinor"]!.GetValue<long>().ShouldBe(amountMinor);
        offer["basePrice"]!["currency"]!.GetValue<string>().ShouldBe("USD");
    }

    private static void AssertOrderIdentity(JsonObject order, string expectedOfferId, string? expectedFamily)
    {
        order["offerId"]!.GetValue<string>().ShouldBe(expectedOfferId);
        if (expectedFamily is null)
        {
            order.ContainsKey("productFamilyId").ShouldBeFalse("an unresolved legacy order must omit productFamilyId");
            order["productFamilyId"].ShouldBeNull();
        }
        else
        {
            order["productFamilyId"]!.GetValue<string>().ShouldBe(expectedFamily);
        }
    }

    private static async Task<ApiResponse> AssertAllIdentitySurfacesAsync(
        OrdersHarness harness,
        CommerceHttp http,
        CustomerAccount account,
        HttpBearer customer,
        HttpBearer admin,
        Guid orderId,
        string idempotencyKey,
        uint basketRevision,
        string expectedOfferId,
        string? expectedFamily,
        CancellationToken cancellationToken)
    {
        _ = harness;
        var detail = await http.GetAsync("/v1/commerce/orders/" + orderId.ToString("D"), customer, cancellationToken).ConfigureAwait(true);
        detail.Status.ShouldBe(HttpStatusCode.OK, detail.Body);
        AssertOrderIdentity(detail.Json().AsObject(), expectedOfferId, expectedFamily);

        var list = await http.GetAsync("/v1/commerce/orders?limit=100", customer, cancellationToken).ConfigureAwait(true);
        list.Status.ShouldBe(HttpStatusCode.OK, list.Body);
        var customerItem = list.Json()["items"]!.AsArray()
            .Single(item => item!["orderId"]!.GetValue<Guid>() == orderId)!
            .AsObject();
        AssertOrderIdentity(customerItem, expectedOfferId, expectedFamily);

        var tenantId = account.TenantId;
        var adminDetail = await http.GetAsync(
            "/v1/admin/commerce/tenants/" + tenantId.ToString("D") + "/orders/" + orderId.ToString("D"),
            admin,
            cancellationToken).ConfigureAwait(true);
        adminDetail.Status.ShouldBe(HttpStatusCode.OK, adminDetail.Body);
        AssertOrderIdentity(adminDetail.Json().AsObject(), expectedOfferId, expectedFamily);

        var adminList = await http.GetAsync(
            "/v1/admin/commerce/tenants/" + tenantId.ToString("D") + "/orders" + TenantOrdersQuery,
            admin,
            cancellationToken).ConfigureAwait(true);
        adminList.Status.ShouldBe(HttpStatusCode.OK, adminList.Body);
        var adminItem = adminList.Json()["items"]!.AsArray()
            .Single(item => item!["orderId"]!.GetValue<Guid>() == orderId)!
            .AsObject();
        AssertOrderIdentity(adminItem, expectedOfferId, expectedFamily);

        var replay = await http.PostAsync(
            "/v1/commerce/orders",
            customer,
            new JsonObject { ["basketRevision"] = basketRevision },
            cancellationToken,
            new Dictionary<string, string>(StringComparer.Ordinal) { ["Idempotency-Key"] = idempotencyKey }).ConfigureAwait(true);
        replay.Status.ShouldBe(HttpStatusCode.Created, replay.Body);
        AssertOrderIdentity(replay.Json()["order"]!.AsObject(), expectedOfferId, expectedFamily);
        return replay;
    }

    private static Task<int> SetLegacyOrderAsync(
        OrdersHarness harness,
        Guid orderId,
        string? productFamilyId,
        string offerId,
        int tier,
        string createdAt,
        CancellationToken cancellationToken)
    {
        const string Sql =
            "UPDATE orders.\"Orders\" " +
            "SET \"ProductFamilyId\" = $1, \"OfferId\" = $2, \"Tier\" = $3, \"CreatedAt\" = $4 " +
            "WHERE \"Id\" = $5";
        return Db.ExecuteAsync(
            harness.Postgres.Orders.ConnectionString,
            Sql,
            cancellationToken,
            productFamilyId,
            offerId,
            tier,
            DateTimeOffset.Parse(createdAt, CultureInfo.InvariantCulture),
            orderId);
    }
}
