using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Commerce.IntegrationTests.Infrastructure;
using Grpc.Core;
using Microsoft.IdentityModel.JsonWebTokens;
using Shouldly;
using Teck.Cloud.Commerce.Contracts;
using Xunit;

namespace Commerce.IntegrationTests.Tests;

/// <summary>Proves a real signed credential from an unrelated realm cannot cross any Commerce trust boundary.</summary>
/// <param name="keycloak">The shared disposable identity provider and real commerce stack.</param>
[Collection(CommerceIntegrationSuite.Name)]
public sealed class CommerceTwoRealmDenialTests(CommerceKeycloakFixture keycloak)
{
    private const string AdminDetailHandler = "Teck.Cloud.Commerce.Orders.Application.Orders.Features.GetAdminOrder.V1.GetAdminOrderHandler";
    private const string AdminCatalogHandler = "Teck.Cloud.Commerce.Orders.Application.Catalog.Features.GetAdminCatalog.V1.GetAdminCatalogHandler";
    private const string EntitlementHandler = "Teck.Cloud.Commerce.Orders.Application.Orders.Features.CheckCurrentEntitlement.V1.CheckCurrentEntitlementHandler";
    private const string LicenseReadHandler = "Teck.Cloud.Commerce.Licensing.Application.Entitlements.Features.GetCurrentLicense.V1.GetCurrentLicenseHandler";
    private const string LicenseVerifyHandler = "Teck.Cloud.Commerce.Licensing.Application.Entitlements.Features.VerifyLicense.V1.VerifyLicenseHandler";
    private const string OrdersEntitlementPath = "/teck.cloud.commerce.orders.v2.Orders/CheckCurrentEntitlement";
    private const string LicensingReadPath = "/teck.cloud.commerce.licensing.v2.Licensing/GetCurrentLicense";
    private const string LicensingVerifyPath = "/teck.cloud.commerce.licensing.v2.Licensing/VerifyLicense";
    private const string OrderStateSql = """SELECT concat_ws('|', "Revision"::text, "PaymentStatus"::text, COALESCE("PaidThrough"::text, '-'), "ApprovalStatus"::text, COALESCE("ApprovalActorId", '-'), COALESCE("ApprovalReason", '-'), COALESCE("ApprovalOccurredAt"::text, '-'), "EvidenceRevision"::text, COALESCE("EvidencePlacementId", '-'), COALESCE("EvidenceReference", '-'), COALESCE("EvidenceRecordedAt"::text, '-'), "DesiredRevision"::text, "DesiredEnabled"::text, "LicenseState"::text, COALESCE("LicenseRevision"::text, '-'), COALESCE("LicenseKeyId", '-'), (SELECT count(*)::text FROM orders."OrderAudit" WHERE "OrderId" = $1)) FROM orders."Orders" WHERE "Id" = $1""";
    private const string LicensingStateSql = "SELECT concat_ws('|', (SELECT count(*)::text FROM licensing.license_generations WHERE tenant_id = $2 AND order_id = $1), (SELECT count(*)::text FROM licensing.license_grants WHERE tenant_id = $2 AND order_id = $1), COALESCE((SELECT string_agg(concat_ws(':', state, desired_revision::text, COALESCE(key_id, '-'), COALESCE(license_revision::text, '-'), COALESCE(expires_at::text, '-'), is_deleted::text), ',' ORDER BY id) FROM licensing.license_grants WHERE tenant_id = $2 AND order_id = $1), '-'), COALESCE((SELECT string_agg(concat_ws(':', desired_revision::text, license_revision::text, fence::text, is_deleted::text), ',' ORDER BY id) FROM licensing.license_generations WHERE tenant_id = $2 AND order_id = $1), '-'))";
    private static readonly string[] DeniedHandlers =
    [
        "Teck.Cloud.Commerce.Orders.Application.Orders.Features.ListAdminOrders.V1.ListAdminOrdersHandler",
        AdminDetailHandler,
        "Teck.Cloud.Commerce.Orders.Application.Orders.Features.DecideOrder.V1.DecideOrderHandler",
        "Teck.Cloud.Commerce.Orders.Application.Orders.Features.RecordPlacementEvidence.V1.RecordPlacementEvidenceHandler",
        AdminCatalogHandler,
        EntitlementHandler,
        LicenseReadHandler,
        LicenseVerifyHandler,
    ];

    private static readonly string[] StaffRoles =
    [
        CommerceAuth.OrdersReadPermission,
        CommerceAuth.OrdersDecidePermission,
        CommerceAuth.PlacementRecordPermission,
    ];

    /// <summary>The second realm's real signed storefront token is denied at all eight Commerce operation boundaries.</summary>
    /// <returns>The denial-matrix assertion task.</returns>
    [Fact]
    public async Task SecondRealmSignedTokenIsDeniedOnEveryCommerceBoundary()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var stack = await keycloak.StackAsync(cancellationToken).ConfigureAwait(true);
        using var customer = new CommerceHttp(stack.CustomerGatewayAddress);
        using var admin = new CommerceHttp(stack.AdminGatewayAddress);
        var scenario = await PrepareScenarioAsync(keycloak, stack, customer, admin, cancellationToken).ConfigureAwait(true);
        using var observed = new HandlerExecutionObserver();
        await AssertPositiveControlsAsync(scenario, observed, cancellationToken).ConfigureAwait(true);
        var baseline = await CaptureBaselineAsync(scenario, observed, cancellationToken).ConfigureAwait(true);

        // A real Keycloak-signed token from a second, unrelated realm with the same storefront
        // client id and a customer-edge audience. It has no staff, admin or workload authority.
        var secondRealmToken = await scenario.Keycloak.SecondRealmStorefrontTokenAsync(cancellationToken).ConfigureAwait(true);
        var primaryToken = await scenario.Keycloak.StaffTokenAsync(scenario.Keycloak.StaffFull, cancellationToken).ConfigureAwait(true);
        var foreignToken = new JsonWebToken(secondRealmToken);
        var primaryHeader = new JsonWebToken(primaryToken);
        foreignToken.Issuer.ShouldBe(scenario.Keycloak.SecondRealmIssuer.AbsoluteUri.TrimEnd('/'));
        foreignToken.Audiences.ShouldContain(CommerceAuth.CommerceCustomerGatewayAudience, StringComparer.Ordinal);
        foreignToken.Azp.ShouldBe(CommerceAuth.CustomerWebClientId);
        foreignToken.Subject.ShouldNotBeNullOrWhiteSpace();
        foreignToken.Kid.ShouldBe(primaryHeader.Kid, "Both realms must use the imported shared signing key so only the issuer differs.");

        await AssertStaffRoutesDeniedAsync(scenario, observed, baseline, secondRealmToken, cancellationToken).ConfigureAwait(true);
        await AssertPrivateRpcsDeniedAsync(scenario, observed, baseline, secondRealmToken, cancellationToken).ConfigureAwait(true);
        await AssertSecondRealmClaimCorrectProfilesDeniedAsync(scenario, observed, cancellationToken).ConfigureAwait(true);
        await AssertNoHandlerOrDurableEffectsAsync(scenario, observed, baseline, cancellationToken).ConfigureAwait(true);
    }

#pragma warning disable SA1204 // Static scenario helpers stay beside the test method that drives them.
    private static async Task<DenialScenario> PrepareScenarioAsync(
        CommerceKeycloakFixture keycloak,
        CommerceStack stack,
        CommerceHttp customer,
        CommerceHttp admin,
        CancellationToken cancellationToken)
    {
        var customerToken = (await keycloak.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true)).AccessToken;
        var staffToken = await keycloak.StaffTokenAsync(keycloak.StaffFull, cancellationToken).ConfigureAwait(true);

        // Primary-realm setup produces a durable active license and a separate paid order whose
        // rejection decision would append an audit row if any staff handler executed.
        var licenseOrder = await CommerceFlow.ActivateAsync(
            stack,
            customer,
            admin,
            keycloak.CustomerA,
            customerToken,
            staffToken,
            "shared",
            [],
            cancellationToken).ConfigureAwait(true);
        var activeCustomer = await CommerceFlow.CustomerOrderAsync(customer, customerToken, licenseOrder.OrderId, cancellationToken).ConfigureAwait(true);
        var licenseDocument = activeCustomer["license"]!["document"]!.GetValue<string>();
        var desiredRevision = await CommerceFlow.DesiredRevisionAsync(stack, licenseOrder.OrderId, cancellationToken).ConfigureAwait(true);

        var staffTarget = await CommerceFlow.CreatePayableOrderAsync(
            stack,
            customer,
            customerToken,
            CommerceTestConfiguration.SharedOfferId,
            [],
            cancellationToken).ConfigureAwait(true);
        stack.Stripe.MarkPaid(staffTarget.OrderId, stack.Stripe.Now.AddMonths(1));
        var paidEvent = "evt_two_realm_" + staffTarget.OrderId.ToString("N");
        await CommerceFlow.WebhookAsync(stack, paidEvent, "checkout.session.completed", staffTarget.OrderId, "checkout.session", cancellationToken).ConfigureAwait(true);
        await CommerceFlow.WaitReceiptCompletedAsync(stack, paidEvent, cancellationToken).ConfigureAwait(true);
        await CommerceFlow.WaitPaymentAsync(stack, staffTarget.OrderId, cancellationToken).ConfigureAwait(true);
        var staffTargetRevisionValue = await Db.ScalarAsync(
            stack.Postgres.Orders.ConnectionString,
            "SELECT \"Revision\" FROM orders.\"Orders\" WHERE \"Id\" = $1",
            cancellationToken,
            staffTarget.OrderId).ConfigureAwait(true);
        return new DenialScenario(
            keycloak,
            stack,
            admin,
            staffToken,
            licenseOrder,
            licenseDocument,
            desiredRevision,
            staffTarget,
            checked((uint)staffTargetRevisionValue));
    }

#pragma warning disable MA0051 // The ordered positive controls read as one acceptance proof.
    private static async Task AssertPositiveControlsAsync(
        DenialScenario scenario,
        HandlerExecutionObserver observed,
        CancellationToken cancellationToken)
    {
        var validAdmin = await CommerceFlow.AdminOrderAsync(
            scenario.Admin,
            scenario.StaffToken,
            scenario.Keycloak.TenantOneId,
            scenario.LicenseOrder.OrderId,
            cancellationToken).ConfigureAwait(true);
        string.Equals((string?)validAdmin["status"], "active", StringComparison.Ordinal).ShouldBeTrue();
        var validCatalog = await scenario.Admin.GetAsync(
            "/v1/admin/commerce/tenants/" + scenario.Keycloak.TenantOneId.ToString("D") + "/catalog",
            scenario.StaffToken,
            cancellationToken).ConfigureAwait(true);
        validCatalog.Status.ShouldBe(HttpStatusCode.OK, validCatalog.Body);
        validCatalog.Json()["offers"]!.AsArray().ShouldContain(offer =>
            string.Equals((string?)offer!["offerId"], CommerceTestConfiguration.SharedOfferId, StringComparison.Ordinal)
            && string.Equals((string?)offer["productFamilyId"], CommerceTestConfiguration.FixtureProductFamilyId, StringComparison.Ordinal));

        var licensingWorkloadToken = await CommerceFlow.LicensingWorkloadTokenAsync(scenario.Keycloak, cancellationToken).ConfigureAwait(true);
        var ordersWorkloadToken = await CommerceFlow.WorkloadTokenAsync(scenario.Keycloak, cancellationToken).ConfigureAwait(true);
        var entitlementReads = scenario.Stack.OrdersStoreReads.Sequence;
        (await CommerceFlow.CheckEntitlementAsync(
            scenario.Stack,
            licensingWorkloadToken,
            scenario.Keycloak.TenantOneId,
            scenario.LicenseOrder.OrderId,
            scenario.LicenseOrder.SubscriptionId,
            scenario.DesiredRevision,
            cancellationToken).ConfigureAwait(true)).ShouldBeTrue();
        scenario.Stack.OrdersStoreReads
            .CorrelatedReads(entitlementReads, scenario.LicenseOrder.OrderId, CommerceStoreReadObserver.OrdersTable)
            .ShouldNotBeEmpty("The authorized entitlement check did not read the authoritative Orders store.");

        var licenseReads = scenario.Stack.LicensingStoreReads.Sequence;
        var currentLicense = await CommerceFlow.GetCurrentLicenseWithTokenAsync(
            scenario.Stack,
            ordersWorkloadToken,
            scenario.Keycloak.TenantOneId,
            scenario.LicenseOrder.OrderId,
            scenario.LicenseOrder.SubscriptionId,
            scenario.DesiredRevision,
            cancellationToken).ConfigureAwait(true);
        _ = currentLicense.License.ShouldNotBeNull();
        scenario.Stack.LicensingStoreReads
            .CorrelatedReads(licenseReads, scenario.LicenseOrder.OrderId, CommerceStoreReadObserver.LicenseGenerationsTable)
            .ShouldNotBeEmpty("The authorized license read did not read the licensing generation store.");
        scenario.Stack.LicensingStoreReads
            .CorrelatedReads(licenseReads, scenario.LicenseOrder.OrderId, CommerceStoreReadObserver.LicenseGrantsTable)
            .ShouldNotBeEmpty("The authorized license read did not read the licensing grant store.");

        var verifyReads = scenario.Stack.LicensingStoreReads.Sequence;
        var verified = await CommerceFlow.VerifyWithTokenAsync(
            scenario.Stack,
            ordersWorkloadToken,
            scenario.LicenseDocument,
            scenario.Keycloak.TenantOneId,
            scenario.LicenseOrder.SubscriptionId,
            cancellationToken).ConfigureAwait(true);
        verified.Valid.ShouldBeTrue();
        scenario.Stack.LicensingStoreReads
            .CorrelatedReads(verifyReads, scenario.LicenseOrder.OrderId, CommerceStoreReadObserver.LicenseGenerationsTable)
            .ShouldNotBeEmpty("The authorized verification did not read the licensing generation store.");
        scenario.Stack.LicensingStoreReads
            .CorrelatedReads(verifyReads, scenario.LicenseOrder.OrderId, CommerceStoreReadObserver.LicenseGrantsTable)
            .ShouldNotBeEmpty("The authorized verification did not read the licensing grant store.");

        await BoundedWait.UntilAsync(
            _ => Task.FromResult(
                observed.HandlerCount(AdminDetailHandler) > 0
                && observed.HandlerCount(AdminCatalogHandler) > 0
                && observed.HandlerCount(EntitlementHandler) > 0
                && observed.HandlerCount(LicenseReadHandler) > 0
                && observed.HandlerCount(LicenseVerifyHandler) > 0),
            TimeSpan.FromSeconds(10),
            "The positive-control handler activities were not observed.",
            cancellationToken).ConfigureAwait(true);
    }

    private static async Task<ObserverBaseline> CaptureBaselineAsync(
        DenialScenario scenario,
        HandlerExecutionObserver observed,
        CancellationToken cancellationToken)
    {
        var handlers = observed.HandlerCounts();
        var ordersHttp = observed.ServerCounts(scenario.Stack.OrdersHttpAddress.Port);
        var ordersRpc = observed.ServerCounts(scenario.Stack.OrdersAddress.Port);
        var licensingRpc = observed.ServerCounts(scenario.Stack.LicensingAddress.Port);

        // Prove the server-span observation itself works before relying on a zero delta.
        ordersHttp.GetValueOrDefault(CommerceFlow.AdminPath(scenario.Keycloak.TenantOneId, scenario.LicenseOrder.OrderId)).ShouldBeGreaterThan(0);
        ordersHttp.GetValueOrDefault("/v1/admin/commerce/tenants/" + scenario.Keycloak.TenantOneId.ToString("D") + "/catalog").ShouldBeGreaterThan(0);
        ordersRpc.GetValueOrDefault(OrdersEntitlementPath).ShouldBeGreaterThan(0);
        licensingRpc.GetValueOrDefault(LicensingReadPath).ShouldBeGreaterThan(0);
        licensingRpc.GetValueOrDefault(LicensingVerifyPath).ShouldBeGreaterThan(0);

        return new ObserverBaseline(
            handlers,
            ordersHttp,
            ordersRpc,
            licensingRpc,
            (await OrderDurableStateAsync(scenario.Stack, scenario.StaffTarget.OrderId, cancellationToken).ConfigureAwait(true)).ShouldNotBeNull(),
            (await OrderDurableStateAsync(scenario.Stack, scenario.LicenseOrder.OrderId, cancellationToken).ConfigureAwait(true)).ShouldNotBeNull(),
            (await LicensingDurableStateAsync(scenario.Stack, scenario.Keycloak.TenantOneId, scenario.StaffTarget.OrderId, cancellationToken).ConfigureAwait(true)).ShouldNotBeNull(),
            (await LicensingDurableStateAsync(scenario.Stack, scenario.Keycloak.TenantOneId, scenario.LicenseOrder.OrderId, cancellationToken).ConfigureAwait(true)).ShouldNotBeNull());
    }
#pragma warning restore MA0051

    private static async Task AssertStaffRoutesDeniedAsync(
        DenialScenario scenario,
        HandlerExecutionObserver observed,
        ObserverBaseline baseline,
        string secondRealmToken,
        CancellationToken cancellationToken)
    {
        var tenantOrdersPath = "/v1/admin/commerce/tenants/" + scenario.Keycloak.TenantOneId.ToString("D") + "/orders";
        var tenantCatalogPath = "/v1/admin/commerce/tenants/" + scenario.Keycloak.TenantOneId.ToString("D") + "/catalog";
        var staffCalls = new (HttpMethod Method, string Path, JsonObject? Body)[]
        {
            (HttpMethod.Get, tenantOrdersPath, null),
            (HttpMethod.Get, tenantOrdersPath + "/" + scenario.StaffTarget.OrderId.ToString("D"), null),
            (HttpMethod.Post, tenantOrdersPath + "/" + scenario.StaffTarget.OrderId.ToString("D") + "/decision", new JsonObject
            {
                ["decision"] = "reject",
                ["reason"] = "second-realm-denied",
                ["expectedRevision"] = scenario.StaffTargetRevision,
            }),
            (HttpMethod.Post, tenantOrdersPath + "/" + scenario.StaffTarget.OrderId.ToString("D") + "/placement-evidence", new JsonObject
            {
                ["placementId"] = CommerceTestConfiguration.SharedPlacementId.ToString("D"),
                ["evidenceReference"] = "second-realm-denied",
                ["expectedRevision"] = scenario.StaffTargetRevision,
            }),
            (HttpMethod.Get, tenantCatalogPath, null),
        };
        foreach (var (method, path, body) in staffCalls)
        {
            var exchangesBefore = observed.TokenExchangeCount();
            var denied = await scenario.Admin.SendAsync(method, path, secondRealmToken, body, cancellationToken).ConfigureAwait(true);
            denied.Status.ShouldBe(HttpStatusCode.Unauthorized);
            denied.Code().ShouldBe(CommerceErrorCodes.Unauthenticated);
            observed.TokenExchangeCount().ShouldBe(exchangesBefore, "The wrong-issuer staff request performed a token exchange: " + path);
        }

        // The denied staff calls never reached the Orders HTTP listener.
        foreach (var path in staffCalls.Select(call => call.Path))
        {
            observed.ServerCount(scenario.Stack.OrdersHttpAddress.Port, path)
                .ShouldBe(baseline.OrdersHttpSpans.GetValueOrDefault(path), path);
        }
    }

    private static async Task AssertPrivateRpcsDeniedAsync(
        DenialScenario scenario,
        HandlerExecutionObserver observed,
        ObserverBaseline baseline,
        string secondRealmToken,
        CancellationToken cancellationToken)
    {
        var entitlementReads = scenario.Stack.OrdersStoreReads.Sequence;
        var entitlementDenied = await Should.ThrowAsync<RpcException>(async () =>
            _ = await CommerceFlow.CheckEntitlementAsync(
                scenario.Stack,
                secondRealmToken,
                scenario.Keycloak.TenantOneId,
                scenario.LicenseOrder.OrderId,
                scenario.LicenseOrder.SubscriptionId,
                scenario.DesiredRevision,
                cancellationToken).ConfigureAwait(false)).ConfigureAwait(true);
        entitlementDenied.StatusCode.ShouldBe(StatusCode.Unauthenticated);
        scenario.Stack.OrdersStoreReads
            .CorrelatedReads(entitlementReads, scenario.LicenseOrder.OrderId)
            .ShouldBeEmpty("The denied entitlement RPC read a business store.");

        var licenseReads = scenario.Stack.LicensingStoreReads.Sequence;
        var licenseDenied = await Should.ThrowAsync<RpcException>(async () =>
            _ = await CommerceFlow.GetCurrentLicenseWithTokenAsync(
                scenario.Stack,
                secondRealmToken,
                scenario.Keycloak.TenantOneId,
                scenario.LicenseOrder.OrderId,
                scenario.LicenseOrder.SubscriptionId,
                scenario.DesiredRevision,
                cancellationToken).ConfigureAwait(false)).ConfigureAwait(true);
        licenseDenied.StatusCode.ShouldBe(StatusCode.Unauthenticated);
        scenario.Stack.LicensingStoreReads
            .CorrelatedReads(licenseReads, scenario.LicenseOrder.OrderId)
            .ShouldBeEmpty("The denied license read RPC read a business store.");

        var verifyReads = scenario.Stack.LicensingStoreReads.Sequence;
        var verifyDenied = await Should.ThrowAsync<RpcException>(async () =>
            _ = await CommerceFlow.VerifyWithTokenAsync(
                scenario.Stack,
                secondRealmToken,
                scenario.LicenseDocument,
                scenario.Keycloak.TenantOneId,
                scenario.LicenseOrder.SubscriptionId,
                cancellationToken).ConfigureAwait(false)).ConfigureAwait(true);
        verifyDenied.StatusCode.ShouldBe(StatusCode.Unauthenticated);
        scenario.Stack.LicensingStoreReads
            .CorrelatedReads(verifyReads, scenario.LicenseOrder.OrderId)
            .ShouldBeEmpty("The denied verification RPC read a business store.");

        // The denied private calls reached the real service listeners, so each observation is an
        // authentication rejection at the intended boundary rather than a transport failure.
        await BoundedWait.UntilAsync(
            _ => Task.FromResult(
                observed.ServerCount(scenario.Stack.OrdersAddress.Port, OrdersEntitlementPath) == baseline.OrdersRpcSpans.GetValueOrDefault(OrdersEntitlementPath) + 1
                && observed.ServerCount(scenario.Stack.LicensingAddress.Port, LicensingReadPath) == baseline.LicensingRpcSpans.GetValueOrDefault(LicensingReadPath) + 1
                && observed.ServerCount(scenario.Stack.LicensingAddress.Port, LicensingVerifyPath) == baseline.LicensingRpcSpans.GetValueOrDefault(LicensingVerifyPath) + 1),
            TimeSpan.FromSeconds(10),
            "The denied private gRPC calls did not reach the real service listeners.",
            cancellationToken).ConfigureAwait(true);
    }

#pragma warning disable MA0051 // The ordered wrong-issuer profile matrix reads as one acceptance proof.
    private static async Task AssertSecondRealmClaimCorrectProfilesDeniedAsync(
        DenialScenario scenario,
        HandlerExecutionObserver observed,
        CancellationToken cancellationToken)
    {
        var staffToken = await scenario.Keycloak.SecondRealmStaffTokenAsync(cancellationToken).ConfigureAwait(true);
        var ordersWorkloadToken = await scenario.Keycloak.SecondRealmOrdersWorkloadTokenAsync(cancellationToken).ConfigureAwait(true);
        var licensingWorkloadToken = await scenario.Keycloak.SecondRealmLicensingWorkloadTokenAsync(cancellationToken).ConfigureAwait(true);

        AssertSecondRealmStaffProfile(scenario, staffToken);
        AssertSecondRealmWorkloadProfile(
            scenario,
            ordersWorkloadToken,
            CommerceAuth.LicensingGrpcAudience,
            CommerceAuth.OrdersWorkloadClientId,
            CommerceAuth.LicenseReadPermission,
            CommerceAuth.LicenseVerifyPermission);
        AssertSecondRealmWorkloadProfile(
            scenario,
            licensingWorkloadToken,
            CommerceAuth.OrdersGrpcAudience,
            CommerceAuth.LicensingWorkloadClientId,
            CommerceAuth.EntitlementCheckPermission);

        // Both realms import the same disposable fixture signing key, so the second-realm token's
        // signature is valid against primary metadata. With matching audience, authorized party and
        // resource roles, the only remaining rejection reason is the issuer claim.
        var primaryStaffKid = new JsonWebToken(scenario.StaffToken).Kid;
        new JsonWebToken(staffToken).Kid.ShouldBe(primaryStaffKid, "The second realm must reuse the primary signing key to isolate issuer rejection.");
        new JsonWebToken(ordersWorkloadToken).Kid.ShouldBe(primaryStaffKid, "The second realm workload must reuse the primary signing key.");
        new JsonWebToken(licensingWorkloadToken).Kid.ShouldBe(primaryStaffKid, "The second realm workload must reuse the primary signing key.");

        var tenantOrdersPath = "/v1/admin/commerce/tenants/" + scenario.Keycloak.TenantOneId.ToString("D") + "/orders";
        var tenantCatalogPath = "/v1/admin/commerce/tenants/" + scenario.Keycloak.TenantOneId.ToString("D") + "/catalog";
        var orderPath = tenantOrdersPath + "/" + scenario.StaffTarget.OrderId.ToString("D");
        var staffCalls = new (HttpMethod Method, string Path, JsonObject? Body)[]
        {
            (HttpMethod.Get, tenantOrdersPath, null),
            (HttpMethod.Get, orderPath, null),
            (HttpMethod.Post, orderPath + "/decision", new JsonObject
            {
                ["decision"] = "reject",
                ["reason"] = "second-realm-staff-denied",
                ["expectedRevision"] = scenario.StaffTargetRevision,
            }),
            (HttpMethod.Post, orderPath + "/placement-evidence", new JsonObject
            {
                ["placementId"] = CommerceTestConfiguration.SharedPlacementId.ToString("D"),
                ["evidenceReference"] = "second-realm-staff-denied",
                ["expectedRevision"] = scenario.StaffTargetRevision,
            }),
            (HttpMethod.Get, tenantCatalogPath, null),
        };
        foreach (var (method, path, body) in staffCalls)
        {
            var spansBefore = observed.ServerCount(scenario.Stack.OrdersHttpAddress.Port, path);
            var exchangesBefore = observed.TokenExchangeCount();
            var denied = await scenario.Admin.SendAsync(method, path, staffToken, body, cancellationToken).ConfigureAwait(true);
            denied.Status.ShouldBe(HttpStatusCode.Unauthorized);
            denied.Code().ShouldBe(CommerceErrorCodes.Unauthenticated);
            observed.TokenExchangeCount().ShouldBe(exchangesBefore, "The wrong-issuer staff request performed a token exchange: " + path);
            observed.ServerCount(scenario.Stack.OrdersHttpAddress.Port, path)
                .ShouldBe(spansBefore, "The wrong-issuer staff request reached the Orders HTTP listener: " + path);
        }

        var ordersRpcBefore = observed.ServerCount(scenario.Stack.OrdersAddress.Port, OrdersEntitlementPath);
        var licensingReadBefore = observed.ServerCount(scenario.Stack.LicensingAddress.Port, LicensingReadPath);
        var licensingVerifyBefore = observed.ServerCount(scenario.Stack.LicensingAddress.Port, LicensingVerifyPath);

        var entitlementReads = scenario.Stack.OrdersStoreReads.Sequence;
        var entitlementDenied = await Should.ThrowAsync<RpcException>(async () =>
            _ = await CommerceFlow.CheckEntitlementAsync(
                scenario.Stack,
                licensingWorkloadToken,
                scenario.Keycloak.TenantOneId,
                scenario.LicenseOrder.OrderId,
                scenario.LicenseOrder.SubscriptionId,
                scenario.DesiredRevision,
                cancellationToken).ConfigureAwait(false)).ConfigureAwait(true);
        entitlementDenied.StatusCode.ShouldBe(StatusCode.Unauthenticated);
        scenario.Stack.OrdersStoreReads
            .CorrelatedReads(entitlementReads, scenario.LicenseOrder.OrderId)
            .ShouldBeEmpty("The wrong-issuer entitlement RPC read a business store.");

        var licenseReads = scenario.Stack.LicensingStoreReads.Sequence;
        var licenseDenied = await Should.ThrowAsync<RpcException>(async () =>
            _ = await CommerceFlow.GetCurrentLicenseWithTokenAsync(
                scenario.Stack,
                ordersWorkloadToken,
                scenario.Keycloak.TenantOneId,
                scenario.LicenseOrder.OrderId,
                scenario.LicenseOrder.SubscriptionId,
                scenario.DesiredRevision,
                cancellationToken).ConfigureAwait(false)).ConfigureAwait(true);
        licenseDenied.StatusCode.ShouldBe(StatusCode.Unauthenticated);
        scenario.Stack.LicensingStoreReads
            .CorrelatedReads(licenseReads, scenario.LicenseOrder.OrderId)
            .ShouldBeEmpty("The wrong-issuer license read RPC read a business store.");

        var verifyReads = scenario.Stack.LicensingStoreReads.Sequence;
        var verifyDenied = await Should.ThrowAsync<RpcException>(async () =>
            _ = await CommerceFlow.VerifyWithTokenAsync(
                scenario.Stack,
                ordersWorkloadToken,
                scenario.LicenseDocument,
                scenario.Keycloak.TenantOneId,
                scenario.LicenseOrder.SubscriptionId,
                cancellationToken).ConfigureAwait(false)).ConfigureAwait(true);
        verifyDenied.StatusCode.ShouldBe(StatusCode.Unauthenticated);
        scenario.Stack.LicensingStoreReads
            .CorrelatedReads(verifyReads, scenario.LicenseOrder.OrderId)
            .ShouldBeEmpty("The wrong-issuer verification RPC read a business store.");

        // The claim-correct credentials reached the real listeners and were rejected before dispatch.
        await BoundedWait.UntilAsync(
            _ => Task.FromResult(
                observed.ServerCount(scenario.Stack.OrdersAddress.Port, OrdersEntitlementPath) == ordersRpcBefore + 1
                && observed.ServerCount(scenario.Stack.LicensingAddress.Port, LicensingReadPath) == licensingReadBefore + 1
                && observed.ServerCount(scenario.Stack.LicensingAddress.Port, LicensingVerifyPath) == licensingVerifyBefore + 1),
            TimeSpan.FromSeconds(10),
            "The wrong-issuer private calls did not reach the real service listeners.",
            cancellationToken).ConfigureAwait(true);
    }
#pragma warning restore MA0051

    private static void AssertSecondRealmStaffProfile(DenialScenario scenario, string token)
    {
        var parsed = new JsonWebToken(token);
        AssertSecondRealmIssuer(scenario, parsed);
        parsed.Audiences.ShouldContain(CommerceAuth.CommerceAdminGatewayAudience, StringComparer.Ordinal);
        parsed.Azp.ShouldBe(CommerceAuth.AdminWebClientId);
        parsed.Claims.FirstOrDefault(claim => string.Equals(claim.Type, "typ", StringComparison.Ordinal))?.Value.ShouldBe("Bearer");
        parsed.Subject.ShouldNotBeNullOrWhiteSpace();
        parsed.ValidTo.ShouldBeGreaterThan(DateTime.UtcNow);
        parsed.Claims.FirstOrDefault(claim => string.Equals(claim.Type, "acr", StringComparison.Ordinal))?.Value.ShouldBe("1", "A direct-grant staff token carries the applicable ACR 1.");
        if (parsed.Claims.FirstOrDefault(claim => string.Equals(claim.Type, "auth_time", StringComparison.Ordinal)) is { } authTime)
        {
            var authenticatedAt = long.Parse(authTime.Value, CultureInfo.InvariantCulture);
            authenticatedAt.ShouldBeLessThanOrEqualTo(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            (DateTimeOffset.UtcNow.ToUnixTimeSeconds() - authenticatedAt).ShouldBeLessThanOrEqualTo(300);
        }

        AssertResourceRoles(token, CommerceAuth.CommerceAdminGatewayAudience, StaffRoles);
    }

    private static void AssertSecondRealmWorkloadProfile(
        DenialScenario scenario,
        string token,
        string audience,
        string authorizedParty,
        params string[] roles)
    {
        var parsed = new JsonWebToken(token);
        AssertSecondRealmIssuer(scenario, parsed);
        parsed.Audiences.ShouldContain(audience, StringComparer.Ordinal);
        parsed.Azp.ShouldBe(authorizedParty);
        parsed.Claims.FirstOrDefault(claim => string.Equals(claim.Type, "typ", StringComparison.Ordinal))?.Value.ShouldBe("Bearer");
        parsed.Subject.ShouldNotBeNullOrWhiteSpace();
        parsed.ValidTo.ShouldBeGreaterThan(DateTime.UtcNow);
        AssertResourceRoles(token, audience, roles);
    }

    private static void AssertSecondRealmIssuer(DenialScenario scenario, JsonWebToken parsed)
    {
        parsed.Issuer.ShouldBe(scenario.Keycloak.SecondRealmIssuer.AbsoluteUri.TrimEnd('/'));
        string.Equals(
            parsed.Issuer,
            scenario.Keycloak.Issuer.AbsoluteUri.TrimEnd('/'),
            StringComparison.Ordinal).ShouldBeFalse();
    }

    private static void AssertResourceRoles(string token, string resource, IReadOnlyList<string> expectedRoles)
    {
        var parts = token.Split('.');
        parts.Length.ShouldBe(3);
        var body = parts[1].Replace('-', '+').Replace('_', '/');
        body = body.PadRight(body.Length + ((4 - (body.Length % 4)) % 4), '=');
        using var document = JsonDocument.Parse(Convert.FromBase64String(body));
        var granted = document.RootElement.TryGetProperty("resource_access", out var access)
            && access.ValueKind == JsonValueKind.Object
            && access.TryGetProperty(resource, out var client)
            && client.ValueKind == JsonValueKind.Object
            && client.TryGetProperty("roles", out var roles)
            && roles.ValueKind == JsonValueKind.Array
            ? roles.EnumerateArray()
                .Where(value => value.ValueKind == JsonValueKind.String)
                .Select(value => value.GetString())
                .OfType<string>()
                .ToArray()
            : throw new InvalidOperationException("The second-realm token has no resource-role bucket for " + resource + ".");
        foreach (var role in expectedRoles)
        {
            granted.Contains(role, StringComparer.Ordinal).ShouldBeTrue("The second-realm token is missing " + role + " for " + resource + ".");
        }
    }

    private static async Task AssertNoHandlerOrDurableEffectsAsync(
        DenialScenario scenario,
        HandlerExecutionObserver observed,
        ObserverBaseline baseline,
        CancellationToken cancellationToken)
    {
        var handlersAfter = observed.HandlerCounts();
        foreach (var handler in DeniedHandlers)
        {
            handlersAfter.GetValueOrDefault(handler).ShouldBe(baseline.HandlerCounts.GetValueOrDefault(handler), handler);
        }

        (await OrderDurableStateAsync(scenario.Stack, scenario.StaffTarget.OrderId, cancellationToken).ConfigureAwait(true)).ShouldBe(baseline.StaffTargetOrderState);
        (await OrderDurableStateAsync(scenario.Stack, scenario.LicenseOrder.OrderId, cancellationToken).ConfigureAwait(true)).ShouldBe(baseline.LicenseOrderState);
        (await LicensingDurableStateAsync(scenario.Stack, scenario.Keycloak.TenantOneId, scenario.StaffTarget.OrderId, cancellationToken).ConfigureAwait(true)).ShouldBe(baseline.StaffTargetLicensingState);
        (await LicensingDurableStateAsync(scenario.Stack, scenario.Keycloak.TenantOneId, scenario.LicenseOrder.OrderId, cancellationToken).ConfigureAwait(true)).ShouldBe(baseline.LicenseOrderLicensingState);
        (await Db.ScalarAsync(
            scenario.Stack.Postgres.Orders.ConnectionString,
            "SELECT count(*) FROM orders.\"OrderAudit\" WHERE \"OrderId\" = $1",
            cancellationToken,
            scenario.StaffTarget.OrderId).ConfigureAwait(true)).ShouldBe(0);
    }

    private static Task<string?> OrderDurableStateAsync(CommerceStack stack, Guid orderId, CancellationToken cancellationToken) =>
        Db.TextAsync(stack.Postgres.Orders.ConnectionString, OrderStateSql, cancellationToken, orderId);

    private static Task<string?> LicensingDurableStateAsync(CommerceStack stack, Guid tenantId, Guid orderId, CancellationToken cancellationToken) =>
        Db.TextAsync(stack.Postgres.Licensing.ConnectionString, LicensingStateSql, cancellationToken, orderId, tenantId.ToString("D"));
#pragma warning restore SA1204

    private sealed record DenialScenario(
        CommerceKeycloakFixture Keycloak,
        CommerceStack Stack,
        CommerceHttp Admin,
        string StaffToken,
        Checkout LicenseOrder,
        string LicenseDocument,
        uint DesiredRevision,
        Checkout StaffTarget,
        uint StaffTargetRevision);

    private sealed record ObserverBaseline(
        Dictionary<string, int> HandlerCounts,
        Dictionary<string, int> OrdersHttpSpans,
        Dictionary<string, int> OrdersRpcSpans,
        Dictionary<string, int> LicensingRpcSpans,
        string StaffTargetOrderState,
        string LicenseOrderState,
        string StaffTargetLicensingState,
        string LicenseOrderLicensingState);

    private sealed class HandlerExecutionObserver : IDisposable
    {
        private readonly ConcurrentQueue<Observation> _observations = new();
        private readonly ActivityListener _listener;

        internal HandlerExecutionObserver()
        {
            _listener = new ActivityListener
            {
                ShouldListenTo = source => string.Equals(source.Name, "Wolverine", StringComparison.Ordinal)
                    || string.Equals(source.Name, "Microsoft.AspNetCore", StringComparison.Ordinal)
                    || string.Equals(source.Name, "Grpc.AspNetCore.Server", StringComparison.Ordinal)
                    || string.Equals(source.Name, "System.Net.Http", StringComparison.Ordinal),
                Sample = AlwaysSample,
                SampleUsingParentId = AlwaysSampleParent,
                ActivityStopped = activity => _observations.Enqueue(new Observation(
                    activity.Source?.Name ?? string.Empty,
                    activity.OperationName,
                    activity.GetTagItem("message.handler") as string,
                    ServerPort(activity),
                    ServerPath(activity),
                    activity.GetTagItem("url.full") as string)),
            };
            ActivitySource.AddActivityListener(_listener);
        }

        public void Dispose() => _listener.Dispose();

        internal int HandlerCount(string handler) => _observations.Count(observation =>
            string.Equals(observation.Handler, handler, StringComparison.Ordinal));

        internal Dictionary<string, int> HandlerCounts() =>
            _observations
                .Where(observation => observation.Handler is not null)
                .GroupBy(observation => observation.Handler!, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);

        internal int ServerCount(int port, string path) => _observations.Count(observation =>
            observation.ListenerPort == port
            && (string.Equals(observation.HttpPath, path, StringComparison.Ordinal)
                || observation.Operation.Contains(path, StringComparison.Ordinal)));

        internal Dictionary<string, int> ServerCounts(int port)
        {
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var observation in _observations.Where(observation => observation.ListenerPort == port))
            {
                var path = observation.HttpPath ?? observation.Operation;
                counts[path] = counts.GetValueOrDefault(path) + 1;
            }

            return counts;
        }

        internal int TokenExchangeCount() => _observations.Count(observation =>
            string.Equals(observation.Source, "System.Net.Http", StringComparison.Ordinal)
            && observation.Url is not null
            && Uri.TryCreate(observation.Url, UriKind.Absolute, out var uri)
            && uri.AbsolutePath.EndsWith("/protocol/openid-connect/token", StringComparison.Ordinal));

#pragma warning disable SA1204 // Static tag readers stay beside the observer that records them.
        private static ActivitySamplingResult AlwaysSample(ref ActivityCreationOptions<ActivityContext> options)
        {
            _ = options;
            return ActivitySamplingResult.AllDataAndRecorded;
        }

        private static ActivitySamplingResult AlwaysSampleParent(ref ActivityCreationOptions<string> options)
        {
            _ = options;
            return ActivitySamplingResult.AllDataAndRecorded;
        }

        private static int? ServerPort(Activity activity) => activity.GetTagItem("server.port") switch
        {
            int value => value,
            long value => checked((int)value),
            string value when int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) => parsed,
            _ => activity.GetTagItem("net.host.port") switch
            {
                int value => value,
                long value => checked((int)value),
                string value when int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) => parsed,
                _ => null,
            },
        };

        private static string? ServerPath(Activity activity) =>
            activity.GetTagItem("url.path") as string
            ?? activity.GetTagItem("http.target") as string;
#pragma warning restore SA1204

        private sealed record Observation(
            string Source,
            string Operation,
            string? Handler,
            int? ListenerPort,
            string? HttpPath,
            string? Url);
    }
}
