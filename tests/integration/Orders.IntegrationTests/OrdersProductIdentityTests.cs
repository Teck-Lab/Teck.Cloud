using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using Shouldly;
using Teck.Cloud.Commerce.Contracts;
using Teck.Cloud.Commerce.Orders.Application.Orders.Identity;
using Teck.Cloud.Commerce.Orders.Application.Orders.Settings;
using Xunit;

namespace Orders.IntegrationTests;

/// <summary>Exercises catalog classification, captured order identity and legacy provenance rules through real Orders HTTP.</summary>
/// <param name="fixture">The isolated Orders host and disposable dependencies.</param>
public sealed class OrdersProductIdentityTests(OrdersHarnessFixture fixture) : IClassFixture<OrdersHarnessFixture>
{
    private const string TenantOrdersQuery = "?limit=100";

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
                Tier = Teck.Cloud.Commerce.Orders.Domain.Common.Tier.Shared,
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
