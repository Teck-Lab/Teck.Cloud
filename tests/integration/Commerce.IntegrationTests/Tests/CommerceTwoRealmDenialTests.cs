using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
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
        EntitlementHandler,
        LicenseReadHandler,
        LicenseVerifyHandler,
    ];

    /// <summary>The second realm's real signed storefront token is denied at all seven Commerce operation boundaries.</summary>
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
        var foreignToken = new JsonWebToken(secondRealmToken);
        foreignToken.Issuer.ShouldBe(scenario.Keycloak.SecondRealmIssuer.AbsoluteUri.TrimEnd('/'));
        foreignToken.Audiences.ShouldContain(CommerceAuth.CommerceCustomerGatewayAudience, StringComparer.Ordinal);
        foreignToken.Azp.ShouldBe(CommerceAuth.CustomerWebClientId);
        foreignToken.Subject.ShouldNotBeNullOrWhiteSpace();

        await AssertStaffRoutesDeniedAsync(scenario, observed, baseline, secondRealmToken, cancellationToken).ConfigureAwait(true);
        await AssertPrivateRpcsDeniedAsync(scenario, observed, baseline, secondRealmToken, cancellationToken).ConfigureAwait(true);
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

        var licensingWorkloadToken = await CommerceFlow.LicensingWorkloadTokenAsync(scenario.Keycloak, cancellationToken).ConfigureAwait(true);
        var ordersWorkloadToken = await CommerceFlow.WorkloadTokenAsync(scenario.Keycloak, cancellationToken).ConfigureAwait(true);
        (await CommerceFlow.CheckEntitlementAsync(
            scenario.Stack,
            licensingWorkloadToken,
            scenario.Keycloak.TenantOneId,
            scenario.LicenseOrder.OrderId,
            scenario.LicenseOrder.SubscriptionId,
            scenario.DesiredRevision,
            cancellationToken).ConfigureAwait(true)).ShouldBeTrue();
        var currentLicense = await CommerceFlow.GetCurrentLicenseWithTokenAsync(
            scenario.Stack,
            ordersWorkloadToken,
            scenario.Keycloak.TenantOneId,
            scenario.LicenseOrder.OrderId,
            scenario.LicenseOrder.SubscriptionId,
            scenario.DesiredRevision,
            cancellationToken).ConfigureAwait(true);
        _ = currentLicense.License.ShouldNotBeNull();
        var verified = await CommerceFlow.VerifyWithTokenAsync(
            scenario.Stack,
            ordersWorkloadToken,
            scenario.LicenseDocument,
            scenario.Keycloak.TenantOneId,
            scenario.LicenseOrder.SubscriptionId,
            cancellationToken).ConfigureAwait(true);
        verified.Valid.ShouldBeTrue();

        await BoundedWait.UntilAsync(
            _ => Task.FromResult(
                observed.HandlerCount(AdminDetailHandler) > 0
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

    private static async Task AssertStaffRoutesDeniedAsync(
        DenialScenario scenario,
        HandlerExecutionObserver observed,
        ObserverBaseline baseline,
        string secondRealmToken,
        CancellationToken cancellationToken)
    {
        var tenantOrdersPath = "/v1/admin/commerce/tenants/" + scenario.Keycloak.TenantOneId.ToString("D") + "/orders";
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
        };
        foreach (var (method, path, body) in staffCalls)
        {
            var denied = await scenario.Admin.SendAsync(method, path, secondRealmToken, body, cancellationToken).ConfigureAwait(true);
            denied.Status.ShouldBe(HttpStatusCode.Unauthorized);
            denied.Code().ShouldBe(CommerceErrorCodes.Unauthenticated);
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

        var verifyDenied = await Should.ThrowAsync<RpcException>(async () =>
            _ = await CommerceFlow.VerifyWithTokenAsync(
                scenario.Stack,
                secondRealmToken,
                scenario.LicenseDocument,
                scenario.Keycloak.TenantOneId,
                scenario.LicenseOrder.SubscriptionId,
                cancellationToken).ConfigureAwait(false)).ConfigureAwait(true);
        verifyDenied.StatusCode.ShouldBe(StatusCode.Unauthenticated);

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
                    || string.Equals(source.Name, "Grpc.AspNetCore.Server", StringComparison.Ordinal),
                Sample = AlwaysSample,
                SampleUsingParentId = AlwaysSampleParent,
                ActivityStopped = activity => _observations.Enqueue(new Observation(
                    activity.OperationName,
                    activity.GetTagItem("message.handler") as string,
                    ServerPort(activity),
                    ServerPath(activity))),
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

        private sealed record Observation(string Operation, string? Handler, int? ListenerPort, string? HttpPath);
    }
}
