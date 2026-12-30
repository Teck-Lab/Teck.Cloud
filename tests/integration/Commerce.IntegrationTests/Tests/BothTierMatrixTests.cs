using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using Commerce.IntegrationTests.Infrastructure;
using Shouldly;
using Teck.Cloud.Commerce.Contracts;
using Xunit;

namespace Commerce.IntegrationTests.Tests;

/// <summary>Real both-tier lifecycle through both gateways, Orders, Licensing, PostgreSQL and RabbitMQ.</summary>
/// <param name="keycloak">The shared disposable identity provider.</param>
[Collection(CommerceIntegrationSuite.Name)]
public sealed class BothTierMatrixTests(CommerceKeycloakFixture keycloak)
{
    /// <summary>Drives one configured tier from basket to a bound, verified license.</summary>
    /// <param name="tier">The selected tier.</param>
    /// <param name="replicaAddOn">Whether the dedicated replica add-on is selected.</param>
    /// <param name="expectedTotal">The immutable server price in minor units.</param>
    /// <returns>The lifecycle assertion task.</returns>
    [Theory]
    [InlineData("shared", false, 1000L)]
    [InlineData("dedicated", true, 3500L)]
    public async Task RealBothTierLifecycle(string tier, bool replicaAddOn, long expectedTotal)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var stack = await keycloak.StackAsync(cancellationToken).ConfigureAwait(true);
        var account = keycloak.CustomerA;
        var customerToken = (await keycloak.CustomerTokenAsync(account, cancellationToken).ConfigureAwait(true)).AccessToken;
        var staffToken = await keycloak.StaffTokenAsync(keycloak.StaffFull, cancellationToken).ConfigureAwait(true);
        using var customer = new CommerceHttp(stack.CustomerGatewayAddress);
        using var admin = new CommerceHttp(stack.AdminGatewayAddress);

        var actor = new LifecycleActor(stack, customer, admin, account, customerToken, staffToken);
        var checkout = await CreatePendingOrderAsync(actor, tier, replicaAddOn, expectedTotal, cancellationToken).ConfigureAwait(true);
        var paidThrough = stack.Stripe.Now.AddMonths(1);
        await MarkOrderPaidAsync(actor, checkout, paidThrough, tier, cancellationToken).ConfigureAwait(true);
        var active = await ApproveAndActivateAsync(actor, checkout, tier, cancellationToken).ConfigureAwait(true);
        await AssertCustomerAccessAsync(actor, checkout, active, "active", cancellationToken).ConfigureAwait(true);
        await AssertActiveLicenseAsync(actor, active, checkout, paidThrough, tier, replicaAddOn, cancellationToken).ConfigureAwait(true);
        await AssertReadyPlacementAsync(actor, checkout, tier, cancellationToken).ConfigureAwait(true);
    }

    /// <summary>A dedicated placement for another tenant cannot be advertised or billed.</summary>
    /// <returns>The tenant-scoped catalog and purchase assertions.</returns>
    [Fact]
    public async Task ReplicaEligibilityFollowsAuthenticatedTenant()
    {
        var ct = TestContext.Current.CancellationToken;
        var stack = await CommerceStack.StartAsync(keycloak, ct).ConfigureAwait(true);
        await using var stackLifetime = stack.ConfigureAwait(true);
        var account = keycloak.CustomerC;
        var token = (await keycloak.CustomerTokenAsync(account, ct).ConfigureAwait(true)).AccessToken;
        using var customer = new CommerceHttp(stack.CustomerGatewayAddress);
        var catalog = await customer.GetAsync("/v1/commerce/catalog", token, ct).ConfigureAwait(true);
        catalog.Status.ShouldBe(HttpStatusCode.OK, catalog.Body);
        var offer = catalog.Json()["offers"]!.AsArray().ShouldHaveSingleItem();
        offer!["offerId"]!.GetValue<string>().ShouldBe(CommerceTestConfiguration.SharedOfferId);
        offer["productFamilyId"]!.GetValue<string>().ShouldBe(CommerceTestConfiguration.FixtureProductFamilyId);

        var basket = await CommerceFlow.PutBasketAsync(customer, token, CommerceTestConfiguration.SharedOfferId, [], ct).ConfigureAwait(true);
        var rejected = await customer.PutAsync(
            "/v1/commerce/basket",
            token,
            new JsonObject
            {
                ["expectedRevision"] = basket.Revision,
                ["selection"] = new JsonObject
                {
                    ["offerId"] = CommerceTestConfiguration.DedicatedOfferId,
                    ["addOnCodes"] = new JsonArray(CommerceTestConfiguration.ReplicaAddOnCode),
                },
            },
            ct).ConfigureAwait(true);
        AssertUnsupportedOption(rejected);
        await AssertLegacyReplicaBasketCannotCheckOutAsync(stack, customer, account, token, basket.Revision, ct).ConfigureAwait(true);
    }

    /// <summary>The staff catalog uses the same tenant-scoped eligibility and family classification as the customer catalog.</summary>
    /// <returns>The staff catalog tenant assertions.</returns>
    [Fact]
    public async Task StaffCatalogFollowsSelectedTenantEligibility()
    {
        var ct = TestContext.Current.CancellationToken;
        var stack = await keycloak.StackAsync(ct).ConfigureAwait(true);
        using var admin = new CommerceHttp(stack.AdminGatewayAddress);
        var staffToken = await keycloak.StaffTokenAsync(keycloak.StaffReadOnly, ct).ConfigureAwait(true);

        var tenantOne = await admin.GetAsync(
            "/v1/admin/commerce/tenants/" + keycloak.TenantOneId.ToString("D") + "/catalog",
            staffToken,
            ct).ConfigureAwait(true);
        tenantOne.Status.ShouldBe(HttpStatusCode.OK, tenantOne.Body);
        var tenantOneOffers = tenantOne.Json()["offers"]!.AsArray();
        tenantOneOffers.Count.ShouldBe(2);
        var shared = tenantOneOffers.Single(offer =>
            string.Equals((string?)offer!["offerId"], CommerceTestConfiguration.SharedOfferId, StringComparison.Ordinal))!;
        shared["productFamilyId"]!.GetValue<string>().ShouldBe(CommerceTestConfiguration.FixtureProductFamilyId);
        shared["basePrice"]!["amountMinor"]!.GetValue<long>().ShouldBe(1_000L);
        var dedicated = tenantOneOffers.Single(offer =>
            string.Equals((string?)offer!["offerId"], CommerceTestConfiguration.DedicatedOfferId, StringComparison.Ordinal))!;
        dedicated["productFamilyId"]!.GetValue<string>().ShouldBe(CommerceTestConfiguration.FixtureProductFamilyId);
        dedicated["basePrice"]!["amountMinor"]!.GetValue<long>().ShouldBe(3_000L);
        var addOn = dedicated["addOns"]!.AsArray().ShouldHaveSingleItem()!;
        addOn["code"]!.GetValue<string>().ShouldBe(CommerceTestConfiguration.ReplicaAddOnCode);
        addOn["productFamilyId"]!.GetValue<string>().ShouldBe(CommerceTestConfiguration.FixtureProductFamilyId);
        addOn["price"]!["amountMinor"]!.GetValue<long>().ShouldBe(500L);

        var tenantTwo = await admin.GetAsync(
            "/v1/admin/commerce/tenants/" + keycloak.TenantTwoId.ToString("D") + "/catalog",
            staffToken,
            ct).ConfigureAwait(true);
        tenantTwo.Status.ShouldBe(HttpStatusCode.OK, tenantTwo.Body);
        var tenantTwoOffer = tenantTwo.Json()["offers"]!.AsArray().ShouldHaveSingleItem()!;
        tenantTwoOffer["offerId"]!.GetValue<string>().ShouldBe(CommerceTestConfiguration.SharedOfferId);
        tenantTwoOffer["productFamilyId"]!.GetValue<string>().ShouldBe(CommerceTestConfiguration.FixtureProductFamilyId);
        tenantTwoOffer["addOns"]!.AsArray().ShouldBeEmpty();

        var unknown = await admin.GetAsync(
            "/v1/admin/commerce/tenants/" + keycloak.DisabledTenantId.ToString("D") + "/catalog",
            staffToken,
            ct).ConfigureAwait(true);
        unknown.Status.ShouldBe(HttpStatusCode.Forbidden, unknown.Body);
        unknown.MediaType.ShouldBe("application/problem+json");
        unknown.IsProblem().ShouldBeTrue(unknown.Body);
        unknown.Code().ShouldBe(CommerceErrorCodes.Forbidden);
        unknown.Body.ShouldNotContain(CommerceTestConfiguration.SharedOfferId, Case.Insensitive);
    }

    /// <summary>A catalog with no eligible offers returns the declared unavailable response.</summary>
    /// <returns>The catalog response assertion.</returns>
    [Fact]
    public async Task CatalogWithoutTenantOffersIsUnavailable()
    {
        var ct = TestContext.Current.CancellationToken;
        var stack = await CommerceStack.StartAsync(keycloak, ct).ConfigureAwait(true);
        await using var lifetime = stack.ConfigureAwait(true);
        var dedicatedOnly = StandardOrdersArguments(stack).Where(static arg =>
            !arg.StartsWith("--CommerceOrders:Catalog:Offers:0:", StringComparison.Ordinal));
        await stack.Orders.RestartAsync([.. dedicatedOnly], ct).ConfigureAwait(true);

        const string catalogPath = "/v1/commerce/catalog";
        using var customer = new CommerceHttp(stack.CustomerGatewayAddress);
        using var admin = new CommerceHttp(stack.AdminGatewayAddress);
        var eligibleToken = (await keycloak.CustomerTokenAsync(keycloak.CustomerB, ct).ConfigureAwait(true)).AccessToken;
        var available = await customer.GetAsync(catalogPath, eligibleToken, ct).ConfigureAwait(true);
        available.Status.ShouldBe(HttpStatusCode.OK, available.Body);
        var offer = available.Json()["offers"]!.AsArray().ShouldHaveSingleItem();
        offer!["offerId"]!.GetValue<string>().ShouldBe(CommerceTestConfiguration.DedicatedOfferId);
        offer["productFamilyId"]!.GetValue<string>().ShouldBe(CommerceTestConfiguration.FixtureProductFamilyId);

        var token = (await keycloak.CustomerTokenAsync(keycloak.CustomerC, ct).ConfigureAwait(true)).AccessToken;
        var catalog = await customer.GetAsync(catalogPath, token, ct).ConfigureAwait(true);
        catalog.Status.ShouldBe(HttpStatusCode.ServiceUnavailable, catalog.Body);
        catalog.Json()["code"]!.GetValue<string>().ShouldBe("dependency_unavailable");

        var staffToken = await keycloak.StaffTokenAsync(keycloak.StaffReadOnly, ct).ConfigureAwait(true);
        var staffCatalogPath = "/v1/admin/commerce/tenants/" + keycloak.TenantTwoId.ToString("D") + "/catalog";
        var staffCatalog = await admin.GetAsync(
            staffCatalogPath,
            staffToken,
            ct).ConfigureAwait(true);
        AssertCatalogUnavailable(staffCatalog);
        staffCatalog.Body.ShouldNotContain(CommerceTestConfiguration.DedicatedOfferId, Case.Insensitive);
        var staffOrdersToken = await CommerceFlow.AdminOrdersTokenAsync(keycloak, staffToken, ct).ConfigureAwait(true);
        using var staffOrders = new CommerceHttp(stack.OrdersHttpAddress);
        var directStaffCatalog = await staffOrders.GetAsync(staffCatalogPath, staffOrdersToken, ct).ConfigureAwait(true);
        AssertCatalogUnavailable(directStaffCatalog);
        directStaffCatalog.Body.ShouldNotContain(CommerceTestConfiguration.DedicatedOfferId, Case.Insensitive);

        var delegated = await CommerceFlow.CustomerOrdersTokenAsync(keycloak, token, keycloak.TenantTwoAlias, ct).ConfigureAwait(true);
        using var orders = new CommerceHttp(stack.OrdersHttpAddress);
        var owningResponse = await orders.GetAsync(catalogPath, delegated, ct).ConfigureAwait(true);
        owningResponse.Status.ShouldBe(HttpStatusCode.ServiceUnavailable, owningResponse.Body);
        owningResponse.Json()["code"]!.GetValue<string>().ShouldBe("dependency_unavailable");
    }

#pragma warning disable MA0051 // The ordered envelope, customer selection and add-on checks read as one proof.
    /// <summary>The staff catalog enforces the frozen 1-20 offer and 20-add-on envelope without truncating or changing customer selection.</summary>
    /// <returns>The staff catalog bound assertions.</returns>
    [Fact]
    public async Task StaffCatalogEnforcesOffersAndAddOnEnvelopeWithoutChangingSelection()
    {
        var ct = TestContext.Current.CancellationToken;
        var stack = await CommerceStack.StartAsync(keycloak, ct).ConfigureAwait(true);
        await using var lifetime = stack.ConfigureAwait(true);
        var baseArgs = StandardOrdersArguments(stack)
            .Where(static arg => !arg.StartsWith("--CommerceOrders:Catalog:", StringComparison.Ordinal))
            .ToArray();
        var staffToken = await keycloak.StaffTokenAsync(keycloak.StaffReadOnly, ct).ConfigureAwait(true);
        var customerToken = (await keycloak.CustomerTokenAsync(keycloak.CustomerC, ct).ConfigureAwait(true)).AccessToken;
        var dedicatedCustomerToken = (await keycloak.CustomerTokenAsync(keycloak.CustomerA, ct).ConfigureAwait(true)).AccessToken;
        using var admin = new CommerceHttp(stack.AdminGatewayAddress);
        using var customer = new CommerceHttp(stack.CustomerGatewayAddress);
        using var staffOrders = new CommerceHttp(stack.OrdersHttpAddress);
        var staffPath = "/v1/admin/commerce/tenants/" + keycloak.TenantTwoId.ToString("D") + "/catalog";

        async Task<ApiResponse> DirectStaffCatalogAsync(string path, CancellationToken cancellationToken)
        {
            var ordersToken = await CommerceFlow.AdminOrdersTokenAsync(keycloak, staffToken, cancellationToken).ConfigureAwait(true);
            return await staffOrders.GetAsync(path, ordersToken, cancellationToken).ConfigureAwait(true);
        }

        await stack.Orders.RestartAsync([.. baseArgs, .. CatalogArguments(20)], ct).ConfigureAwait(true);
        var full = await admin.GetAsync(staffPath, staffToken, ct).ConfigureAwait(true);
        full.Status.ShouldBe(HttpStatusCode.OK, full.Body);
        full.MediaType.ShouldBe("application/json");
        var offers = full.Json()["offers"]!.AsArray();
        offers.Count.ShouldBe(20);
        offers.Select(offer => offer!["offerId"]!.GetValue<string>()).ShouldBe(Enumerable.Range(0, 20).Select(OfferId));
        var customerCatalog = await customer.GetAsync("/v1/commerce/catalog", customerToken, ct).ConfigureAwait(true);
        customerCatalog.Status.ShouldBe(HttpStatusCode.OK, customerCatalog.Body);
        customerCatalog.Json()["offers"]!.AsArray().Count.ShouldBe(20);
        var selected = await CommerceFlow.PutBasketAsync(customer, customerToken, OfferId(12), [], ct).ConfigureAwait(true);
        selected.Selected.ShouldBeTrue();
        selected.TotalMinor.ShouldBe(1_012L);

        await stack.Orders.RestartAsync([.. baseArgs, .. CatalogArguments(21)], ct).ConfigureAwait(true);
        var overflow = await admin.GetAsync(staffPath, staffToken, ct).ConfigureAwait(true);
        AssertCatalogUnavailable(overflow);
        overflow.Body.ShouldNotContain(OfferId(0), Case.Insensitive);
        overflow.Body.ShouldNotContain(OfferId(20), Case.Insensitive);
        var directOverflow = await DirectStaffCatalogAsync(staffPath, ct).ConfigureAwait(true);
        AssertCatalogUnavailable(directOverflow);
        directOverflow.Body.ShouldNotContain(OfferId(0), Case.Insensitive);
        directOverflow.Body.ShouldNotContain(OfferId(20), Case.Insensitive);
        var stillSelectable = await CommerceFlow.PutBasketAsync(customer, customerToken, OfferId(20), [], ct).ConfigureAwait(true);
        stillSelectable.Selected.ShouldBeTrue();
        stillSelectable.TotalMinor.ShouldBe(1_020L);

        await stack.Orders.RestartAsync([.. baseArgs, .. DedicatedAddOnArguments(21)], ct).ConfigureAwait(true);
        var addOnPath = "/v1/admin/commerce/tenants/" + keycloak.TenantOneId.ToString("D") + "/catalog";
        var addOnOverflow = await admin.GetAsync(addOnPath, staffToken, ct).ConfigureAwait(true);
        AssertCatalogUnavailable(addOnOverflow);
        addOnOverflow.Body.ShouldNotContain(CommerceTestConfiguration.DedicatedOfferId, Case.Insensitive);
        var directAddOnOverflow = await DirectStaffCatalogAsync(addOnPath, ct).ConfigureAwait(true);
        AssertCatalogUnavailable(directAddOnOverflow);
        directAddOnOverflow.Body.ShouldNotContain(CommerceTestConfiguration.DedicatedOfferId, Case.Insensitive);

        var overlongOfferId = new string('o', 65);
        await stack.Orders.RestartAsync(
            [
                .. baseArgs,
                .. SingleOfferArguments("fixture-overlong-valid", "Valid fixture offer"),
                .. SingleOfferArguments(overlongOfferId, "Overlong fixture offer", index: 1),
            ],
            ct).ConfigureAwait(true);
        var overlongIdCatalog = await admin.GetAsync(staffPath, staffToken, ct).ConfigureAwait(true);
        AssertCatalogUnavailable(overlongIdCatalog);
        overlongIdCatalog.Body.ShouldNotContain(overlongOfferId, Case.Insensitive);
        overlongIdCatalog.Body.ShouldNotContain("fixture-overlong-valid", Case.Insensitive);
        var directOverlongIdCatalog = await DirectStaffCatalogAsync(staffPath, ct).ConfigureAwait(true);
        AssertCatalogUnavailable(directOverlongIdCatalog);
        directOverlongIdCatalog.Body.ShouldNotContain(overlongOfferId, Case.Insensitive);
        directOverlongIdCatalog.Body.ShouldNotContain("fixture-overlong-valid", Case.Insensitive);
        var validStillSelectable = await CommerceFlow.PutBasketAsync(customer, customerToken, "fixture-overlong-valid", [], ct).ConfigureAwait(true);
        validStillSelectable.Selected.ShouldBeTrue();
        validStillSelectable.TotalMinor.ShouldBe(1_000L);

        var overlongOfferName = new string('n', 121);
        await stack.Orders.RestartAsync([.. baseArgs, .. SingleOfferArguments("fixture-overlong-name", overlongOfferName)], ct).ConfigureAwait(true);
        var overlongNameCatalog = await admin.GetAsync(staffPath, staffToken, ct).ConfigureAwait(true);
        AssertCatalogUnavailable(overlongNameCatalog);
        overlongNameCatalog.Body.ShouldNotContain(overlongOfferName, Case.Insensitive);
        var directOverlongNameCatalog = await DirectStaffCatalogAsync(staffPath, ct).ConfigureAwait(true);
        AssertCatalogUnavailable(directOverlongNameCatalog);
        directOverlongNameCatalog.Body.ShouldNotContain(overlongOfferName, Case.Insensitive);
        var overlongNameSelection = await CommerceFlow.PutBasketAsync(customer, customerToken, "fixture-overlong-name", [], ct).ConfigureAwait(true);
        overlongNameSelection.Selected.ShouldBeTrue();
        overlongNameSelection.TotalMinor.ShouldBe(1_000L);

        var overlongAddOnName = new string('a', 121);
        await stack.Orders.RestartAsync([.. baseArgs, .. DedicatedAddOnArguments(1, overlongAddOnName)], ct).ConfigureAwait(true);
        var overlongAddOnPath = "/v1/admin/commerce/tenants/" + keycloak.TenantOneId.ToString("D") + "/catalog";
        var overlongAddOnCatalog = await admin.GetAsync(overlongAddOnPath, staffToken, ct).ConfigureAwait(true);
        AssertCatalogUnavailable(overlongAddOnCatalog);
        overlongAddOnCatalog.Body.ShouldNotContain(overlongAddOnName, Case.Insensitive);
        var directOverlongAddOnCatalog = await DirectStaffCatalogAsync(overlongAddOnPath, ct).ConfigureAwait(true);
        AssertCatalogUnavailable(directOverlongAddOnCatalog);
        directOverlongAddOnCatalog.Body.ShouldNotContain(overlongAddOnName, Case.Insensitive);
        var overlongAddOnSelection = await CommerceFlow.PutBasketAsync(
            customer,
            dedicatedCustomerToken,
            CommerceTestConfiguration.DedicatedOfferId,
            [CommerceTestConfiguration.ReplicaAddOnCode],
            ct).ConfigureAwait(true);
        overlongAddOnSelection.Selected.ShouldBeTrue();
        overlongAddOnSelection.TotalMinor.ShouldBe(3_500L);
#pragma warning restore MA0051
    }

    /// <summary>A dedicated primary does not inherit replica access from another tenant.</summary>
    /// <returns>The tenant-scoped offer and purchase assertions.</returns>
    [Fact]
    public async Task DedicatedPrimaryCannotUseAnotherTenantsReplica()
    {
        var ct = TestContext.Current.CancellationToken;
        var stack = await CommerceStack.StartAsync(keycloak, ct).ConfigureAwait(true);
        await using var lifetime = stack.ConfigureAwait(true);
        await stack.Orders.RestartAsync(
            [
                .. StandardOrdersArguments(stack),
                "--CommerceOrders:Placements:2:PlacementId=dedicated-primary-only",
                "--CommerceOrders:Placements:2:Tier=dedicated",
                "--CommerceOrders:Placements:2:PrimarySecretReference=" + CommerceTestConfiguration.DedicatedPlacementReference,
                "--CommerceOrders:Placements:2:DedicatedTenantId=" + keycloak.TenantTwoId.ToString("D"),
            ],
            ct).ConfigureAwait(true);

        var account = keycloak.CustomerC;
        using var customer = new CommerceHttp(stack.CustomerGatewayAddress);
        var token = (await keycloak.CustomerTokenAsync(account, ct).ConfigureAwait(true)).AccessToken;
        var otherToken = (await keycloak.CustomerTokenAsync(keycloak.CustomerB, ct).ConfigureAwait(true)).AccessToken;
        var dedicated = await DedicatedOfferAsync(customer, token, ct).ConfigureAwait(true);
        dedicated["productFamilyId"]!.GetValue<string>().ShouldBe(CommerceTestConfiguration.FixtureProductFamilyId);
        dedicated["addOns"]!.AsArray().ShouldBeEmpty();
        var other = await DedicatedOfferAsync(customer, otherToken, ct).ConfigureAwait(true);
        other["productFamilyId"]!.GetValue<string>().ShouldBe(CommerceTestConfiguration.FixtureProductFamilyId);
        var otherAddOn = other["addOns"]!.AsArray().ShouldHaveSingleItem()!;
        otherAddOn["code"]!.GetValue<string>().ShouldBe(CommerceTestConfiguration.ReplicaAddOnCode);
        otherAddOn["productFamilyId"]!.GetValue<string>().ShouldBe(CommerceTestConfiguration.FixtureProductFamilyId);

        var basket = await CommerceFlow.PutBasketAsync(customer, token, CommerceTestConfiguration.DedicatedOfferId, [], ct).ConfigureAwait(true);
        AssertUnsupportedOption(await customer.PutAsync(
            "/v1/commerce/basket",
            token,
            new JsonObject
            {
                ["expectedRevision"] = basket.Revision,
                ["selection"] = new JsonObject
                {
                    ["offerId"] = CommerceTestConfiguration.DedicatedOfferId,
                    ["addOnCodes"] = new JsonArray(CommerceTestConfiguration.ReplicaAddOnCode),
                },
            },
            ct).ConfigureAwait(true));
        await AssertLegacyReplicaBasketCannotCheckOutAsync(stack, customer, account, token, basket.Revision, ct).ConfigureAwait(true);
    }

    /// <summary>A signed paid notification alone never substitutes for the authoritative unpaid read on either tier.</summary>
    /// <param name="tier">The selected tier.</param>
    /// <param name="replicaAddOn">Whether the dedicated replica add-on is selected.</param>
    /// <param name="expectedTotal">The immutable server price in minor units.</param>
    /// <returns>The notification-versus-authority assertion task.</returns>
    [Theory]
    [InlineData("shared", false, 1000L)]
    [InlineData("dedicated", true, 3500L)]
    public async Task PaidNotificationAloneNeverActivatesEitherTier(
        string tier,
        bool replicaAddOn,
        long expectedTotal)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var stack = await keycloak.StackAsync(cancellationToken).ConfigureAwait(true);
        var account = keycloak.CustomerA;
        var customerToken = (await keycloak.CustomerTokenAsync(account, cancellationToken).ConfigureAwait(true)).AccessToken;
        var staffToken = await keycloak.StaffTokenAsync(keycloak.StaffFull, cancellationToken).ConfigureAwait(true);
        using var customer = new CommerceHttp(stack.CustomerGatewayAddress);
        using var admin = new CommerceHttp(stack.AdminGatewayAddress);
        var actor = new LifecycleActor(stack, customer, admin, account, customerToken, staffToken);
        var checkout = await CreatePendingOrderAsync(actor, tier, replicaAddOn, expectedTotal, cancellationToken).ConfigureAwait(true);

        // The notification payload claims a completed paid session while the
        // provider's authoritative session, invoice and charge all stay unpaid.
        var eventId = "evt_paid_notification_" + Guid.NewGuid().ToString("N");
        var payload = stack.Stripe.PaidCheckoutSessionWebhookPayload(eventId, "checkout.session.completed", checkout.OrderId);
        var signature = stack.Stripe.SignatureHeader(payload, DateTimeOffset.UtcNow);
        using var webhook = new CommerceHttp(stack.OrdersHttpAddress);
        var response = await webhook.PostRawAsync(
            CommerceFlow.WebhookPath,
            payload,
            new Dictionary<string, string>(StringComparer.Ordinal) { ["Stripe-Signature"] = signature },
            cancellationToken).ConfigureAwait(true);
        response.Status.ShouldBeOneOf(HttpStatusCode.OK, HttpStatusCode.Accepted, HttpStatusCode.NoContent);
        await CommerceFlow.WaitReceiptCompletedAsync(stack, eventId, cancellationToken).ConfigureAwait(true);

        (await Db.ScalarAsync(
            actor.Stack.Postgres.Orders.ConnectionString,
            "SELECT \"PaymentStatus\" FROM orders.\"Orders\" WHERE \"Id\" = $1",
            cancellationToken,
            checkout.OrderId).ConfigureAwait(true)).ShouldBe(1);
        (await Db.TimestampAsync(
            actor.Stack.Postgres.Orders.ConnectionString,
            "SELECT \"PaidThrough\" FROM orders.\"Orders\" WHERE \"Id\" = $1",
            cancellationToken,
            checkout.OrderId).ConfigureAwait(true)).ShouldBeNull();
        var unpaid = await CommerceFlow.CustomerOrderAsync(actor.Customer, actor.CustomerToken, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        string.Equals((string?)unpaid["status"], "pendingPayment", StringComparison.Ordinal).ShouldBeTrue(unpaid.ToJsonString());
        unpaid["license"].ShouldBeNull();
        (await ActiveGrantCountAsync(actor.Stack, checkout.OrderId, cancellationToken).ConfigureAwait(true)).ShouldBe(0);

        // The same order does move to paid once the authoritative provider read
        // changes, proving the assertion above discriminates notification claims
        // from server-side evidence rather than blocking all paid transitions.
        var paidThrough = stack.Stripe.Now.AddMonths(1);
        await MarkOrderPaidAsync(actor, checkout, paidThrough, tier, cancellationToken).ConfigureAwait(true);
        var paid = await CommerceFlow.CustomerOrderAsync(actor.Customer, actor.CustomerToken, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        string.Equals((string?)paid["status"], "pendingApproval", StringComparison.Ordinal).ShouldBeTrue(paid.ToJsonString());
        paid["license"].ShouldBeNull();
        await AssertCustomerAccessAsync(actor, checkout, paid, "pendingApproval", cancellationToken).ConfigureAwait(true);
        (await ActiveGrantCountAsync(actor.Stack, checkout.OrderId, cancellationToken).ConfigureAwait(true)).ShouldBe(0);
    }

#pragma warning disable MA0051 // The end-to-end order setup keeps its billing, state, and identity assertions together.
    private static async Task<Checkout> CreatePendingOrderAsync(
        LifecycleActor actor,
        string tier,
        bool replicaAddOn,
        long expectedTotal,
        CancellationToken cancellationToken)
    {
        var offerId = string.Equals(tier, "shared", StringComparison.Ordinal)
            ? CommerceTestConfiguration.SharedOfferId
            : CommerceTestConfiguration.DedicatedOfferId;
        string[] addOns = replicaAddOn ? [CommerceTestConfiguration.ReplicaAddOnCode] : [];

        var offer = await CommerceFlow.OfferAsync(actor.Customer, actor.CustomerToken, offerId, cancellationToken).ConfigureAwait(true);
        string.Equals((string?)offer["tier"], tier, StringComparison.Ordinal).ShouldBeTrue();
        offer["productFamilyId"]!.GetValue<string>().ShouldBe(CommerceTestConfiguration.FixtureProductFamilyId);
        if (replicaAddOn)
        {
            var addOn = offer["addOns"]!.AsArray().ShouldHaveSingleItem();
            addOn!["code"]!.GetValue<string>().ShouldBe(CommerceTestConfiguration.ReplicaAddOnCode);
            addOn["productFamilyId"]!.GetValue<string>().ShouldBe(CommerceTestConfiguration.FixtureProductFamilyId);
            await AssertUnsupportedAddOnRejectedAsync(actor, offerId, cancellationToken).ConfigureAwait(true);
        }
        else
        {
            offer["addOns"]!.AsArray().Count.ShouldBe(0);
        }

        var checkout = await CommerceFlow.CreatePayableOrderAsync(actor.Stack, actor.Customer, actor.CustomerToken, offerId, addOns, cancellationToken).ConfigureAwait(true);
        checkout.TotalMinor.ShouldBe(expectedTotal);
        checkout.CheckoutUrl.ShouldNotBeNull().ShouldStartWith("https://checkout.stripe.test/");
        checkout.Order["offerId"]!.GetValue<string>().ShouldBe(offerId);
        checkout.Order["productFamilyId"]!.GetValue<string>().ShouldBe(CommerceTestConfiguration.FixtureProductFamilyId);

        var committedTotal = await Db.ScalarAsync(
            actor.Stack.Postgres.Orders.ConnectionString,
            "SELECT \"TotalAmountMinor\" FROM orders.\"Orders\" WHERE \"Id\" = $1",
            cancellationToken,
            checkout.OrderId).ConfigureAwait(true);
        committedTotal.ShouldBe(expectedTotal);

        var unpaidEvent = "evt_unpaid_" + Guid.NewGuid().ToString("N");
        await CommerceFlow.WebhookAsync(actor.Stack, unpaidEvent, "checkout.session.completed", checkout.OrderId, "checkout.session", cancellationToken).ConfigureAwait(true);
        await CommerceFlow.WaitReceiptCompletedAsync(actor.Stack, unpaidEvent, cancellationToken).ConfigureAwait(true);
        (await Db.ScalarAsync(
            actor.Stack.Postgres.Orders.ConnectionString,
            "SELECT \"PaymentStatus\" FROM orders.\"Orders\" WHERE \"Id\" = $1",
            cancellationToken,
            checkout.OrderId).ConfigureAwait(true)).ShouldBe(1);
        (await Db.TimestampAsync(
            actor.Stack.Postgres.Orders.ConnectionString,
            "SELECT \"PaidThrough\" FROM orders.\"Orders\" WHERE \"Id\" = $1",
            cancellationToken,
            checkout.OrderId).ConfigureAwait(true)).ShouldBeNull();

        var pendingAdmin = await CommerceFlow.AdminOrderAsync(actor.Admin, actor.StaffToken, actor.Account.TenantId, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        string.Equals((string?)pendingAdmin["payment"]!["status"], "pending", StringComparison.Ordinal).ShouldBeTrue();
        pendingAdmin["payment"]!["paidThrough"].ShouldBeNull();
        string.Equals((string?)pendingAdmin["status"], "pendingPayment", StringComparison.Ordinal).ShouldBeTrue();

        var unpaidCustomer = await CommerceFlow.CustomerOrderAsync(actor.Customer, actor.CustomerToken, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        string.Equals((string?)unpaidCustomer["status"], "pendingPayment", StringComparison.Ordinal).ShouldBeTrue();
        unpaidCustomer["license"].ShouldBeNull();
        AssertOrderIdentity(pendingAdmin, offerId);
        AssertOrderIdentity(unpaidCustomer, offerId);

        return checkout;
    }
#pragma warning restore MA0051

    private static void AssertOrderIdentity(JsonNode order, string offerId)
    {
        order["offerId"]!.GetValue<string>().ShouldBe(offerId);
        order["productFamilyId"]!.GetValue<string>().ShouldBe(CommerceTestConfiguration.FixtureProductFamilyId);
    }

    private static async Task AssertUnsupportedAddOnRejectedAsync(LifecycleActor actor, string offerId, CancellationToken cancellationToken)
    {
        var basket = await actor.Customer.GetAsync("/v1/commerce/basket", actor.CustomerToken, cancellationToken).ConfigureAwait(true);
        basket.Status.ShouldBe(HttpStatusCode.OK, basket.Body);
        var rejected = await actor.Customer.PutAsync(
            "/v1/commerce/basket",
            actor.CustomerToken,
            new JsonObject
            {
                ["expectedRevision"] = basket.Json()["revision"]!.GetValue<uint>(),
                ["selection"] = new JsonObject { ["offerId"] = offerId, ["addOnCodes"] = new JsonArray("unverifiedFixtureCapability") },
            },
            cancellationToken).ConfigureAwait(true);
        AssertUnsupportedOption(rejected);
    }

    private static string[] StandardOrdersArguments(CommerceStack stack) => CommerceTestConfiguration.Orders(
        stack.Keycloak,
        stack.Postgres,
        stack.Rabbit,
        stack.Redis,
        stack.Stripe,
        stack.OrdersAddress,
        stack.OrdersHttpAddress,
        stack.LicensingAddress);

    private static async Task<JsonNode> DedicatedOfferAsync(CommerceHttp customer, string token, CancellationToken cancellationToken)
    {
        var catalog = await customer.GetAsync("/v1/commerce/catalog", token, cancellationToken).ConfigureAwait(true);
        catalog.Status.ShouldBe(HttpStatusCode.OK, catalog.Body);
        return catalog.Json()["offers"]!.AsArray().Single(static offer =>
            string.Equals(offer?["offerId"]?.GetValue<string>(), CommerceTestConfiguration.DedicatedOfferId, StringComparison.Ordinal))!;
    }

    private static async Task AssertLegacyReplicaBasketCannotCheckOutAsync(
        CommerceStack stack,
        CommerceHttp customer,
        CustomerAccount account,
        string token,
        uint revision,
        CancellationToken cancellationToken)
    {
        var connection = stack.Postgres.Orders.ConnectionString;

        // Model a basket saved before tenant-specific eligibility was enforced.
        (await Db.ExecuteAsync(
            connection,
            "UPDATE orders.\"Baskets\" SET \"OfferId\" = $1, \"AddOnCodesCsv\" = $2 WHERE \"TenantId\" = $3 AND \"SubjectId\" = $4",
            cancellationToken,
            CommerceTestConfiguration.DedicatedOfferId,
            CommerceTestConfiguration.ReplicaAddOnCode,
            account.TenantId.ToString("D"),
            account.SubjectId).ConfigureAwait(true)).ShouldBe(1);
        var key = Guid.NewGuid().ToString("D");
        var rejected = await customer.PostAsync(
            "/v1/commerce/orders",
            token,
            new JsonObject { ["basketRevision"] = revision },
            cancellationToken,
            new Dictionary<string, string>(StringComparer.Ordinal) { ["Idempotency-Key"] = key }).ConfigureAwait(true);
        rejected.Status.ShouldBe(HttpStatusCode.Conflict, rejected.Body);
        rejected.Json()["code"]!.GetValue<string>().ShouldBe("invalid_transition");
        (await Db.ScalarAsync(connection, "SELECT count(*) FROM orders.\"Orders\"", cancellationToken).ConfigureAwait(true)).ShouldBe(0);
    }

    private static List<string> CatalogArguments(int offers)
    {
        var arguments = new List<string>
        {
            "--CommerceOrders:Catalog:Currency=USD",
        };
        for (var index = 0; index < offers; index++)
        {
            var prefix = "--CommerceOrders:Catalog:Offers:" + index.ToString(CultureInfo.InvariantCulture) + ":";
            arguments.Add(prefix + "OfferId=" + OfferId(index));
            arguments.Add(prefix + "ProductFamilyId=" + CommerceTestConfiguration.FixtureProductFamilyId);
            arguments.Add(prefix + "Tier=shared");
            arguments.Add(prefix + "DisplayName=Fixture shared " + index.ToString(CultureInfo.InvariantCulture));
            arguments.Add(prefix + "AmountMinor=" + (1_000 + index).ToString(CultureInfo.InvariantCulture));
        }

        return arguments;
    }

    private static List<string> DedicatedAddOnArguments(int addOns, string? firstAddOnDisplayName = null)
    {
        var arguments = new List<string>
        {
            "--CommerceOrders:Catalog:Currency=USD",
            "--CommerceOrders:Catalog:Offers:0:OfferId=" + CommerceTestConfiguration.DedicatedOfferId,
            "--CommerceOrders:Catalog:Offers:0:ProductFamilyId=" + CommerceTestConfiguration.FixtureProductFamilyId,
            "--CommerceOrders:Catalog:Offers:0:Tier=dedicated",
            "--CommerceOrders:Catalog:Offers:0:DisplayName=Fixture dedicated overflow",
            "--CommerceOrders:Catalog:Offers:0:AmountMinor=3000",
        };
        for (var index = 0; index < addOns; index++)
        {
            var prefix = "--CommerceOrders:Catalog:Offers:0:AddOns:" + index.ToString(CultureInfo.InvariantCulture) + ":";
            arguments.Add(prefix + "Code=" + CommerceTestConfiguration.ReplicaAddOnCode);
            arguments.Add(prefix + "DisplayName=" + (index == 0 && firstAddOnDisplayName is not null
                ? firstAddOnDisplayName
                : "Fixture replica " + index.ToString(CultureInfo.InvariantCulture)));
            arguments.Add(prefix + "AmountMinor=500");
        }

        return arguments;
    }

    private static List<string> SingleOfferArguments(string offerId, string displayName, int index = 0)
    {
        var prefix = "--CommerceOrders:Catalog:Offers:" + index.ToString(CultureInfo.InvariantCulture) + ":";
        return
        [
            "--CommerceOrders:Catalog:Currency=USD",
            prefix + "OfferId=" + offerId,
            prefix + "ProductFamilyId=" + CommerceTestConfiguration.FixtureProductFamilyId,
            prefix + "Tier=shared",
            prefix + "DisplayName=" + displayName,
            prefix + "AmountMinor=1000",
        ];
    }

    private static string OfferId(int index) => "fixture-shared-" + index.ToString("D2", CultureInfo.InvariantCulture);

    private static void AssertCatalogUnavailable(ApiResponse response)
    {
        response.Status.ShouldBe(HttpStatusCode.ServiceUnavailable, response.Body);
        response.MediaType.ShouldBe("application/problem+json");
        response.IsProblem().ShouldBeTrue();
        response.Code().ShouldBe(CommerceErrorCodes.DependencyUnavailable);
    }

    private static void AssertUnsupportedOption(ApiResponse rejected)
    {
        rejected.Status.ShouldBe(HttpStatusCode.UnprocessableEntity, rejected.Body);
        rejected.Json()["code"]!.GetValue<string>().ShouldBe("unsupported_option");
    }

    private static async Task AssertCustomerAccessAsync(
        LifecycleActor actor,
        Checkout checkout,
        JsonObject gatewayOrder,
        string expectedStatus,
        CancellationToken cancellationToken)
    {
        var identity = actor.Stack.Keycloak;
        using var orders = new CommerceHttp(actor.Stack.OrdersHttpAddress);
        var ownerToken = await CommerceFlow.CustomerOrdersTokenAsync(identity, actor.CustomerToken, identity.TenantOneAlias, cancellationToken).ConfigureAwait(true);
        var owner = await CommerceFlow.CustomerOrderAsync(orders, ownerToken, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        var orderId = checkout.OrderId.ToString("D");
        gatewayOrder["orderId"]!.GetValue<string>().ShouldBe(orderId);
        owner["orderId"]!.GetValue<string>().ShouldBe(orderId);
        owner["status"]!.GetValue<string>().ShouldBe(expectedStatus);
        owner.ContainsKey("license").ShouldBeTrue();
        JsonNode.DeepEquals(owner["license"], gatewayOrder["license"]).ShouldBeTrue();

        var path = "/v1/commerce/orders/" + orderId;
        await AssertDeniedAsync(identity.CustomerB, identity.TenantOneAlias).ConfigureAwait(true);
        await AssertDeniedAsync(identity.CustomerC, identity.TenantTwoAlias).ConfigureAwait(true);

        async Task AssertDeniedAsync(CustomerAccount account, string alias)
        {
            var token = (await identity.CustomerTokenAsync(account, cancellationToken).ConfigureAwait(true)).AccessToken;
            AssertOrderHidden(await actor.Customer.GetAsync(path, token, cancellationToken).ConfigureAwait(true));
            var delegated = await CommerceFlow.CustomerOrdersTokenAsync(identity, token, alias, cancellationToken).ConfigureAwait(true);
            AssertOrderHidden(await orders.GetAsync(path, delegated, cancellationToken).ConfigureAwait(true));
        }

        void AssertOrderHidden(ApiResponse response)
        {
            response.Status.ShouldBe(HttpStatusCode.NotFound);
            var problem = response.Json().AsObject();
            problem["code"]!.GetValue<string>().ShouldBe("not_found");
            problem.ContainsKey("order").ShouldBeFalse();
            problem.ContainsKey("orderId").ShouldBeFalse();
            problem.ContainsKey("subscriptionId").ShouldBeFalse();
            problem.ContainsKey("document").ShouldBeFalse();
            response.Body.ShouldNotContain(orderId, Case.Insensitive);
            response.Body.ShouldNotContain(checkout.SubscriptionId.ToString("D"), Case.Insensitive);
            response.Body.ShouldNotContain("license", Case.Insensitive);
        }
    }

    private static async Task MarkOrderPaidAsync(
        LifecycleActor actor,
        Checkout checkout,
        DateTimeOffset paidThrough,
        string tier,
        CancellationToken cancellationToken)
    {
        actor.Stack.Stripe.MarkPaid(checkout.OrderId, paidThrough);
        var paidEvent = "evt_paid_" + Guid.NewGuid().ToString("N");
        await CommerceFlow.WebhookAsync(actor.Stack, paidEvent, "checkout.session.completed", checkout.OrderId, "checkout.session", cancellationToken).ConfigureAwait(true);
        await CommerceFlow.WaitReceiptCompletedAsync(actor.Stack, paidEvent, cancellationToken).ConfigureAwait(true);
        await CommerceFlow.WaitPaymentAsync(actor.Stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        var committedPaidThrough = await Db.TimestampAsync(
            actor.Stack.Postgres.Orders.ConnectionString,
            "SELECT \"PaidThrough\" FROM orders.\"Orders\" WHERE \"Id\" = $1",
            cancellationToken,
            checkout.OrderId).ConfigureAwait(true);
        _ = committedPaidThrough.ShouldNotBeNull();
        Math.Abs((committedPaidThrough.Value - paidThrough).TotalSeconds).ShouldBeLessThan(1);

        var paidAdmin = await CommerceFlow.AdminOrderAsync(actor.Admin, actor.StaffToken, actor.Account.TenantId, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        string.Equals((string?)paidAdmin["payment"]!["status"], "paid", StringComparison.Ordinal).ShouldBeTrue();
        var adminPaidThrough = DateTimeOffset.Parse(paidAdmin["payment"]!["paidThrough"]!.GetValue<string>(), CultureInfo.InvariantCulture);
        Math.Abs((adminPaidThrough - paidThrough).TotalSeconds).ShouldBeLessThan(1);
        string.Equals((string?)paidAdmin["status"], "pendingApproval", StringComparison.Ordinal).ShouldBeTrue();
        paidAdmin["license"].ShouldBeNull();
        var paidCustomer = await CommerceFlow.CustomerOrderAsync(actor.Customer, actor.CustomerToken, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        string.Equals((string?)paidCustomer["status"], "pendingApproval", StringComparison.Ordinal).ShouldBeTrue();
        paidCustomer["license"].ShouldBeNull();
        (await ActiveGrantCountAsync(actor.Stack, checkout.OrderId, cancellationToken).ConfigureAwait(true)).ShouldBe(0);
        await AssertReadOnlyStaffDeniedAsync(actor, checkout.OrderId, paidAdmin, tier, cancellationToken).ConfigureAwait(true);
    }

    private static async Task AssertReadOnlyStaffDeniedAsync(
        LifecycleActor actor,
        Guid orderId,
        JsonObject paidAdmin,
        string tier,
        CancellationToken cancellationToken)
    {
        var identity = actor.Stack.Keycloak;
        var token = await identity.StaffTokenAsync(identity.StaffReadOnly, cancellationToken).ConfigureAwait(true);
        var tenantId = actor.Account.TenantId;
        var revision = paidAdmin["revision"]!.GetValue<uint>();
        var auditCount = await AuditCountAsync().ConfigureAwait(true);
        var decision = await CommerceFlow.AdminDecisionAsync(
            actor.Admin, token, tenantId, orderId, "approve", "read-only-approval", revision, cancellationToken).ConfigureAwait(true);
        decision.Status.ShouldBe(HttpStatusCode.Forbidden);
        var evidence = await CommerceFlow.AdminEvidenceAsync(
            actor.Admin, token, tenantId, orderId, PlacementId(tier), "read-only-evidence", revision, cancellationToken).ConfigureAwait(true);
        evidence.Status.ShouldBe(HttpStatusCode.Forbidden);

        var unchanged = await CommerceFlow.AdminOrderAsync(actor.Admin, actor.StaffToken, tenantId, orderId, cancellationToken).ConfigureAwait(true);
        unchanged["status"]!.GetValue<string>().ShouldBe("pendingApproval");
        (await AuditCountAsync().ConfigureAwait(true)).ShouldBe(auditCount);
        (await ActiveGrantCountAsync(actor.Stack, orderId, cancellationToken).ConfigureAwait(true)).ShouldBe(0);

        Task<long> AuditCountAsync()
        {
            return Db.ScalarAsync(
                actor.Stack.Postgres.Orders.ConnectionString,
                "SELECT count(*) FROM orders.\"OrderAudit\" WHERE \"OrderId\" = $1",
                cancellationToken,
                orderId);
        }
    }

    private static async Task<JsonObject> ApproveAndActivateAsync(
        LifecycleActor actor,
        Checkout checkout,
        string tier,
        CancellationToken cancellationToken)
    {
        var approved = await CommerceFlow.ApproveAsync(
            actor.Stack,
            actor.Admin,
            actor.StaffToken,
            actor.Account.TenantId,
            checkout.OrderId,
            "fixture-approved-" + tier,
            cancellationToken).ConfigureAwait(true);
        string.Equals((string?)approved["status"], "pendingReadiness", StringComparison.Ordinal).ShouldBeTrue();
        string.Equals((string?)approved["fulfillment"]!["status"], "awaitingEvidence", StringComparison.Ordinal).ShouldBeTrue();
        (await ActiveGrantCountAsync(actor.Stack, checkout.OrderId, cancellationToken).ConfigureAwait(true)).ShouldBe(0);

        _ = await CommerceFlow.RecordEvidenceAsync(
            actor.Stack,
            actor.Admin,
            actor.StaffToken,
            actor.Account.TenantId,
            checkout.OrderId,
            checkout.SubscriptionId,
            tier,
            "fixture-evidence-" + tier + "-" + Guid.NewGuid().ToString("N"),
            cancellationToken).ConfigureAwait(true);
        await actor.Stack.RestartOrdersAsync(cancellationToken).ConfigureAwait(true);
        return await CommerceFlow.WaitActiveAsync(
            actor.Stack,
            actor.Customer,
            actor.Admin,
            actor.CustomerToken,
            actor.StaffToken,
            actor.Account.TenantId,
            checkout.OrderId,
            cancellationToken).ConfigureAwait(true);
    }

    private static async Task AssertActiveLicenseAsync(
        LifecycleActor actor,
        JsonObject active,
        Checkout checkout,
        DateTimeOffset paidThrough,
        string tier,
        bool replicaAddOn,
        CancellationToken cancellationToken)
    {
        var license = active["license"].ShouldNotBeNull().AsObject();
        var document = license["document"]!.GetValue<string>();
        document.ShouldNotBeNullOrWhiteSpace();
        license["keyId"]!.GetValue<string>().ShouldBe("K1");
        var revision = license["revision"]!.GetValue<uint>();
        revision.ShouldBeGreaterThan(0u);

        var verified = await CommerceFlow.VerifyAsync(actor.Stack, document, actor.Account.TenantId, checkout.SubscriptionId, cancellationToken).ConfigureAwait(true);
        verified.Valid.ShouldBeTrue();
        verified.Claims.KeyId.ShouldBe("K1");
        verified.Claims.Revision.ShouldBe(revision);
        verified.Claims.TenantId.ShouldBe(actor.Account.TenantId.ToString("D"));
        verified.Claims.OrderId.ShouldBe(checkout.OrderId.ToString("D"));
        verified.Claims.SubscriptionId.ShouldBe(checkout.SubscriptionId.ToString("D"));
        verified.Claims.Tier.ToString().ShouldBe(string.Equals(tier, "shared", StringComparison.Ordinal) ? "Shared" : "Dedicated");
        string[] addOns = replicaAddOn ? [CommerceTestConfiguration.ReplicaAddOnCode] : [];
        verified.Claims.AddOnCodes.Count.ShouldBe(addOns.Length);
        foreach (var code in addOns)
        {
            verified.Claims.AddOnCodes.ShouldContain(code, StringComparer.Ordinal);
        }

        var expiresAt = DateTimeOffset.Parse(license["expiresAt"]!.GetValue<string>(), CultureInfo.InvariantCulture);
        Math.Abs((verified.Claims.ExpiresAt.ToDateTimeOffset() - expiresAt).TotalSeconds).ShouldBeLessThan(1);
        expiresAt.ShouldBeLessThanOrEqualTo(paidThrough.AddSeconds(1));
        var proofObservedAt = await Db.TimestampAsync(
            actor.Stack.Postgres.Orders.ConnectionString,
            "SELECT \"ProofObservedAt\" FROM orders.\"Orders\" WHERE \"Id\" = $1",
            cancellationToken,
            checkout.OrderId).ConfigureAwait(true);
        _ = proofObservedAt.ShouldNotBeNull();
        expiresAt.ShouldBeLessThanOrEqualTo(proofObservedAt.Value.AddMinutes(15).AddSeconds(1));
    }

    private static async Task AssertReadyPlacementAsync(
        LifecycleActor actor,
        Checkout checkout,
        string tier,
        CancellationToken cancellationToken)
    {
        var desiredRevision = await CommerceFlow.DesiredRevisionAsync(actor.Stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        var activeGrants = await ActiveGrantCountAsync(actor.Stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        activeGrants.ShouldBe(1);
        var grantRevision = await Db.ScalarAsync(
            actor.Stack.Postgres.Licensing.ConnectionString,
            "SELECT desired_revision FROM licensing.license_grants WHERE order_id = $1 AND state = 'active'",
            cancellationToken,
            checkout.OrderId).ConfigureAwait(true);
        grantRevision.ShouldBe(desiredRevision);

        var readyAdmin = await CommerceFlow.AdminOrderAsync(actor.Admin, actor.StaffToken, actor.Account.TenantId, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        string.Equals((string?)readyAdmin["fulfillment"]!["status"], "ready", StringComparison.Ordinal).ShouldBeTrue();
        readyAdmin["fulfillment"]!["failureCode"].ShouldBeNull();
        readyAdmin["fulfillment"]!["placementId"]!.GetValue<string>().ShouldBe(PlacementId(tier).ToString("D"));
        var auditActions = readyAdmin["audit"]!.AsArray().Select(entry => (string?)entry!["action"]).ToArray();
        auditActions.ShouldContain("approve", StringComparer.Ordinal);
        auditActions.ShouldContain("recordPlacementEvidence", StringComparer.Ordinal);
    }

    private static Guid PlacementId(string tier) => string.Equals(tier, "dedicated", StringComparison.Ordinal)
        ? CommerceTestConfiguration.DedicatedPlacementId
        : CommerceTestConfiguration.SharedPlacementId;

    private static Task<long> ActiveGrantCountAsync(CommerceStack stack, Guid orderId, CancellationToken cancellationToken) =>
        Db.ScalarAsync(
            stack.Postgres.Licensing.ConnectionString,
            "SELECT count(*) FROM licensing.license_grants WHERE order_id = $1 AND state = 'active' AND is_deleted = false",
            cancellationToken,
            orderId);

    private sealed record LifecycleActor(
        CommerceStack Stack,
        CommerceHttp Customer,
        CommerceHttp Admin,
        CustomerAccount Account,
        string CustomerToken,
        string StaffToken);
}
