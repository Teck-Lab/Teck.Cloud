using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Commerce.IntegrationTests.Infrastructure;
using Grpc.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.Kiota.Abstractions;
using Npgsql;
using SharedKernel.Core.MultiTenancy;
using SharedKernel.Infrastructure.MultiTenancy;
using Shouldly;
using Teck.Cloud.Commerce.Contracts;
using Xunit;

namespace Commerce.IntegrationTests.Tests;

/// <summary>Proves a same-realm principal without staff roles is denied before delegation, forwarding, tenant binding or private RPC execution.</summary>
/// <param name="keycloak">The shared disposable identity provider and real commerce stack.</param>
[Collection(CommerceIntegrationSuite.Name)]
public sealed class CommerceSameRealmDenialTests(CommerceKeycloakFixture keycloak)
{
    private const string ListAdminHandler = "Teck.Cloud.Commerce.Orders.Application.Orders.Features.ListAdminOrders.V1.ListAdminOrdersHandler";
    private const string AdminDetailHandler = "Teck.Cloud.Commerce.Orders.Application.Orders.Features.GetAdminOrder.V1.GetAdminOrderHandler";
    private const string DecideHandler = "Teck.Cloud.Commerce.Orders.Application.Orders.Features.DecideOrder.V1.DecideOrderHandler";
    private const string PlacementHandler = "Teck.Cloud.Commerce.Orders.Application.Orders.Features.RecordPlacementEvidence.V1.RecordPlacementEvidenceHandler";
    private const string CatalogHandler = "Teck.Cloud.Commerce.Orders.Application.Catalog.Features.GetAdminCatalog.V1.GetAdminCatalogHandler";
    private const string EntitlementHandler = "Teck.Cloud.Commerce.Orders.Application.Orders.Features.CheckCurrentEntitlement.V1.CheckCurrentEntitlementHandler";
    private const string LicenseReadHandler = "Teck.Cloud.Commerce.Licensing.Application.Entitlements.Features.GetCurrentLicense.V1.GetCurrentLicenseHandler";
    private const string LicenseVerifyHandler = "Teck.Cloud.Commerce.Licensing.Application.Entitlements.Features.VerifyLicense.V1.VerifyLicenseHandler";
    private const string OrdersEntitlementPath = "/teck.cloud.commerce.orders.v2.Orders/CheckCurrentEntitlement";
    private const string LicensingReadPath = "/teck.cloud.commerce.licensing.v2.Licensing/GetCurrentLicense";
    private const string LicensingVerifyPath = "/teck.cloud.commerce.licensing.v2.Licensing/VerifyLicense";
    private const string OrderStateSql = """SELECT concat_ws('|', "Revision"::text, "PaymentStatus"::text, COALESCE("PaidThrough"::text, '-'), "ApprovalStatus"::text, COALESCE("ApprovalActorId", '-'), COALESCE("ApprovalReason", '-'), COALESCE("ApprovalOccurredAt"::text, '-'), "EvidenceRevision"::text, COALESCE("EvidencePlacementId", '-'), COALESCE("EvidenceReference", '-'), COALESCE("EvidenceRecordedAt"::text, '-'), "DesiredRevision"::text, "DesiredEnabled"::text, "LicenseState"::text, COALESCE("LicenseRevision"::text, '-'), COALESCE("LicenseKeyId", '-'), (SELECT count(*)::text FROM orders."OrderAudit" WHERE "OrderId" = $1)) FROM orders."Orders" WHERE "Id" = $1""";
    private const string LicensingStateSql = "SELECT concat_ws('|', (SELECT count(*)::text FROM licensing.license_generations WHERE tenant_id = $2 AND order_id = $1), (SELECT count(*)::text FROM licensing.license_grants WHERE tenant_id = $2 AND order_id = $1), COALESCE((SELECT string_agg(concat_ws(':', state, desired_revision::text, COALESCE(key_id, '-'), COALESCE(license_revision::text, '-'), COALESCE(expires_at::text, '-'), is_deleted::text), ',' ORDER BY id) FROM licensing.license_grants WHERE tenant_id = $2 AND order_id = $1), '-'), COALESCE((SELECT string_agg(concat_ws(':', desired_revision::text, license_revision::text, fence::text, is_deleted::text), ',' ORDER BY id) FROM licensing.license_generations WHERE tenant_id = $2 AND order_id = $1), '-'))";
    private const string AuditTotalSql = "SELECT count(*) FROM orders.\"OrderAudit\"";
    private const string OrderAuditCountSql = "SELECT count(*) FROM orders.\"OrderAudit\" WHERE \"OrderId\" = $1";
    private static readonly string[] StaffRoles =
    [
        CommerceAuth.OrdersReadPermission,
        CommerceAuth.OrdersDecidePermission,
        CommerceAuth.PlacementRecordPermission,
    ];

    private static readonly string[] StaffHandlers =
    [
        ListAdminHandler,
        AdminDetailHandler,
        DecideHandler,
        PlacementHandler,
        CatalogHandler,
    ];

    private static readonly string[] PrivateHandlers =
    [
        EntitlementHandler,
        LicenseReadHandler,
        LicenseVerifyHandler,
    ];

    private static readonly string[] AllHandlers = [.. StaffHandlers, .. PrivateHandlers];

    /// <summary>A real primary-realm staff token without roles is denied at the edge, at Orders tenant binding and at every private RPC without side effects.</summary>
    /// <returns>The denial-matrix assertion task.</returns>
    [Fact]
    public async Task SameRealmStaffWithoutRolesIsDeniedAtEveryCommerceBoundary()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var stack = await keycloak.StackAsync(cancellationToken).ConfigureAwait(true);
        using var customer = new CommerceHttp(stack.CustomerGatewayAddress);
        using var admin = new CommerceHttp(stack.AdminGatewayAddress);
        using var orders = new CommerceHttp(stack.OrdersHttpAddress);
        using var observed = new CommerceBoundaryObserver();

        // A real primary-realm direct grant: correct admin-edge audience and azp=admin, no staff or realm roles.
        var noRoleToken = await keycloak.StaffTokenWithoutRolesAsync(cancellationToken).ConfigureAwait(true);
        AssertPrimaryStaffToken(noRoleToken, keycloak, keycloak.StaffNoRoles.SubjectId, expectStaffRoles: false);
        var staffToken = await keycloak.StaffTokenAsync(keycloak.StaffFull, cancellationToken).ConfigureAwait(true);
        AssertPrimaryStaffToken(staffToken, keycloak, keycloak.StaffFull.SubjectId, expectStaffRoles: true);
        var customerToken = (await keycloak.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true)).AccessToken;

        var scenario = await PrepareScenarioAsync(keycloak, stack, customer, admin, customerToken, staffToken, cancellationToken).ConfigureAwait(true);
        var staffOrdersToken = await CommerceFlow.AdminOrdersTokenAsync(keycloak, staffToken, cancellationToken).ConfigureAwait(true);
        AssertExchangedHttpToken(staffOrdersToken, keycloak, keycloak.StaffFull.SubjectId, expectStaffRoles: true);
        await AssertPrimaryPositiveControlsAsync(scenario, observed, orders, staffToken, staffOrdersToken, cancellationToken).ConfigureAwait(true);

        // The same roleless subject is accepted by the real admin-edge exchange. The exchange is fixture
        // activity, so it is completed before the no-side-effect baseline is captured.
        var noRoleOrdersToken = await CommerceFlow.AdminOrdersTokenAsync(keycloak, noRoleToken, cancellationToken).ConfigureAwait(true);
        AssertExchangedHttpToken(noRoleOrdersToken, keycloak, keycloak.StaffNoRoles.SubjectId, expectStaffRoles: false);
        var initial = await CaptureSideEffectsAsync(scenario, observed, cancellationToken).ConfigureAwait(true);

        // 1. The valid ingress credential reaches the real admin edge, but the missing route role stops
        //    the request before any token exchange or Orders forwarding.
        await AssertIngressWithoutRolesDeniedAsync(scenario, observed, noRoleToken, cancellationToken).ConfigureAwait(true);

        // 2. Orders must reject the exchanged HTTP token on the named role before parsing or resolving
        //    the administrative tenant path.
        await AssertExchangedTokenDeniedBeforeTenantBindingAsync(scenario, observed, orders, noRoleOrdersToken, cancellationToken).ConfigureAwait(true);

        // 3. The same HTTP token is a clearly unauthorized primary token for every private RPC.
        await AssertPrivateRpcsDeniedWithoutSideEffectsAsync(scenario, observed, noRoleOrdersToken, cancellationToken).ConfigureAwait(true);

        await AssertNoHandlerOrDurableEffectsAsync(scenario, observed, initial, cancellationToken).ConfigureAwait(true);
    }

#pragma warning disable MA0051 // The per-operation authorization matrix reads as one acceptance proof.
    /// <summary>The full staff principal reaches all four gateway operations while each operation requires its own role.</summary>
    /// <returns>The per-operation authorization and pre-tenant-read assertion task.</returns>
    [Fact]
    public async Task SameRealmStaffOperationRolesAreEnforcedPerOperation()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var stack = await keycloak.StackAsync(cancellationToken).ConfigureAwait(true);
        using var customer = new CommerceHttp(stack.CustomerGatewayAddress);
        using var admin = new CommerceHttp(stack.AdminGatewayAddress);
        using var orders = new CommerceHttp(stack.OrdersHttpAddress);
        using var observed = new CommerceBoundaryObserver();

        var customerToken = (await keycloak.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true)).AccessToken;
        var staffToken = await keycloak.StaffTokenAsync(keycloak.StaffFull, cancellationToken).ConfigureAwait(true);
        AssertPrimaryStaffToken(staffToken, keycloak, keycloak.StaffFull.SubjectId, expectStaffRoles: true);
        var scenario = await PrepareScenarioAsync(keycloak, stack, customer, admin, customerToken, staffToken, cancellationToken).ConfigureAwait(true);

        var evidenceTarget = await CreatePaidTargetAsync(scenario, customer, customerToken, "evt_role_matrix_evidence_", cancellationToken).ConfigureAwait(true);
        await AssertAllStaffRoutesAuthorizedAsync(scenario, evidenceTarget, staffToken, cancellationToken).ConfigureAwait(true);

        // Each primary token carries exactly one real staff role. It authenticates at the edge but
        // lacks the named role of the addressed operation.
        var decideOnlyToken = await keycloak.StaffTokenAsync(keycloak.StaffDecideOnly, cancellationToken).ConfigureAwait(true);
        var placementOnlyToken = await keycloak.StaffTokenAsync(keycloak.StaffPlacementOnly, cancellationToken).ConfigureAwait(true);
        AssertPrimaryStaffTokenWithRoles(decideOnlyToken, keycloak, keycloak.StaffDecideOnly.SubjectId, CommerceAuth.OrdersDecidePermission);
        AssertPrimaryStaffTokenWithRoles(placementOnlyToken, keycloak, keycloak.StaffPlacementOnly.SubjectId, CommerceAuth.PlacementRecordPermission);
        var decideOnlyOrdersToken = await CommerceFlow.AdminOrdersTokenAsync(keycloak, decideOnlyToken, cancellationToken).ConfigureAwait(true);
        var placementOnlyOrdersToken = await CommerceFlow.AdminOrdersTokenAsync(keycloak, placementOnlyToken, cancellationToken).ConfigureAwait(true);
        AssertExchangedHttpTokenWithRoles(
            decideOnlyOrdersToken,
            keycloak,
            keycloak.StaffDecideOnly.SubjectId,
            CommerceAuth.OrdersDecidePermission);
        AssertExchangedHttpTokenWithRoles(
            placementOnlyOrdersToken,
            keycloak,
            keycloak.StaffPlacementOnly.SubjectId,
            CommerceAuth.PlacementRecordPermission);

        // The same operation roles in a different resource bucket must not authorize the gateway.
        var wrongResourceToken = await keycloak.StaffTokenWrongResourceAsync(cancellationToken).ConfigureAwait(true);
        AssertWrongResourceStaffToken(wrongResourceToken, keycloak, keycloak.StaffWrongResource.SubjectId);

        var tenant = scenario.Keycloak.TenantOneId;
        var tenantOrdersPath = TenantOrdersPath(tenant.ToString("D"));
        var orderPath = tenantOrdersPath + "/" + scenario.StaffTarget.OrderId.ToString("D");
        var listCall = new OperationCall(Method: HttpMethod.Get, Path: tenantOrdersPath, Body: null, Handler: ListAdminHandler);
        var catalogCall = new OperationCall(
            Method: HttpMethod.Get,
            Path: TenantCatalogPath(tenant.ToString("D")),
            Body: null,
            Handler: CatalogHandler);
        var detailCall = new OperationCall(Method: HttpMethod.Get, Path: orderPath, Body: null, Handler: AdminDetailHandler);
        var decisionCall = new OperationCall(
            Method: HttpMethod.Post,
            Path: orderPath + "/decision",
            Body: new JsonObject
            {
                ["decision"] = "reject",
                ["reason"] = "role-matrix-denied",
                ["expectedRevision"] = scenario.StaffTargetRevision,
            },
            Handler: DecideHandler);
        var evidenceCall = new OperationCall(
            Method: HttpMethod.Post,
            Path: orderPath + "/placement-evidence",
            Body: new JsonObject
            {
                ["placementId"] = CommerceTestConfiguration.SharedPlacementId.ToString("D"),
                ["evidenceReference"] = "role-matrix-denied",
                ["expectedRevision"] = scenario.StaffTargetRevision,
            },
            Handler: PlacementHandler);

        // A decision-only token cannot read or record evidence; a placement-only token cannot decide.
        await AssertEdgeOperationRoleDeniedAsync(scenario, observed, decideOnlyToken, listCall, cancellationToken).ConfigureAwait(true);
        await AssertDirectOperationRoleDeniedAsync(scenario, observed, orders, decideOnlyOrdersToken, listCall, cancellationToken).ConfigureAwait(true);
        await AssertEdgeOperationRoleDeniedAsync(scenario, observed, decideOnlyToken, detailCall, cancellationToken).ConfigureAwait(true);
        await AssertDirectOperationRoleDeniedAsync(scenario, observed, orders, decideOnlyOrdersToken, detailCall, cancellationToken).ConfigureAwait(true);
        await AssertEdgeOperationRoleDeniedAsync(scenario, observed, decideOnlyToken, catalogCall, cancellationToken).ConfigureAwait(true);
        await AssertDirectOperationRoleDeniedAsync(scenario, observed, orders, decideOnlyOrdersToken, catalogCall, cancellationToken).ConfigureAwait(true);
        await AssertEdgeOperationRoleDeniedAsync(scenario, observed, placementOnlyToken, catalogCall, cancellationToken).ConfigureAwait(true);
        await AssertDirectOperationRoleDeniedAsync(scenario, observed, orders, placementOnlyOrdersToken, catalogCall, cancellationToken).ConfigureAwait(true);
        await AssertEdgeOperationRoleDeniedAsync(scenario, observed, placementOnlyToken, decisionCall, cancellationToken).ConfigureAwait(true);
        await AssertDirectOperationRoleDeniedAsync(scenario, observed, orders, placementOnlyOrdersToken, decisionCall, cancellationToken).ConfigureAwait(true);
        await AssertEdgeOperationRoleDeniedAsync(scenario, observed, decideOnlyToken, evidenceCall, cancellationToken).ConfigureAwait(true);
        await AssertDirectOperationRoleDeniedAsync(scenario, observed, orders, decideOnlyOrdersToken, evidenceCall, cancellationToken).ConfigureAwait(true);

        // All three operation roles exist, but under commerce-orders-http rather than the admin
        // gateway bucket. The edge must ignore the wrong-resource grants for every operation.
        await AssertEdgeOperationRoleDeniedAsync(scenario, observed, wrongResourceToken, listCall, cancellationToken).ConfigureAwait(true);
        await AssertEdgeOperationRoleDeniedAsync(scenario, observed, wrongResourceToken, detailCall, cancellationToken).ConfigureAwait(true);
        await AssertEdgeOperationRoleDeniedAsync(scenario, observed, wrongResourceToken, catalogCall, cancellationToken).ConfigureAwait(true);
        await AssertEdgeOperationRoleDeniedAsync(scenario, observed, wrongResourceToken, decisionCall, cancellationToken).ConfigureAwait(true);
        await AssertEdgeOperationRoleDeniedAsync(scenario, observed, wrongResourceToken, evidenceCall, cancellationToken).ConfigureAwait(true);

        // The inverse bucket: valid ingress roles but no Orders role. The gateway accepts the token,
        // while Orders rejects its delegated form before tenant binding for every operation.
        var ingressOnlyToken = await keycloak.StaffTokenIngressOnlyAsync(cancellationToken).ConfigureAwait(true);
        AssertIngressOnlyStaffToken(ingressOnlyToken, keycloak, keycloak.StaffIngressOnly.SubjectId);
        var ingressOnlyOrdersToken = await CommerceFlow.AdminOrdersTokenAsync(keycloak, ingressOnlyToken, cancellationToken).ConfigureAwait(true);
        AssertExchangedHttpToken(ingressOnlyOrdersToken, keycloak, keycloak.StaffIngressOnly.SubjectId, expectStaffRoles: false);

        // The exact delegated JWT presented to Orders preserves the ingress principal and the ingress
        // resource role, while its Orders HTTP resource bucket carries no staff role. These direct
        // Orders calls send exactly this token.
        AssertDelegatedWatchdogToken(
            ingressOnlyToken,
            ingressOnlyOrdersToken,
            keycloak,
            keycloak.StaffIngressOnly.SubjectId);
        await AssertDirectOperationRoleDeniedAsync(scenario, observed, orders, ingressOnlyOrdersToken, listCall, cancellationToken).ConfigureAwait(true);
        await AssertDirectOperationRoleDeniedAsync(scenario, observed, orders, ingressOnlyOrdersToken, detailCall, cancellationToken).ConfigureAwait(true);
        await AssertDirectOperationRoleDeniedAsync(scenario, observed, orders, ingressOnlyOrdersToken, catalogCall, cancellationToken).ConfigureAwait(true);
        await AssertDirectOperationRoleDeniedAsync(scenario, observed, orders, ingressOnlyOrdersToken, decisionCall, cancellationToken).ConfigureAwait(true);
        await AssertDirectOperationRoleDeniedAsync(scenario, observed, orders, ingressOnlyOrdersToken, evidenceCall, cancellationToken).ConfigureAwait(true);
    }
#pragma warning restore MA0051

#pragma warning disable MA0051 // The denial matrix and authorized controls share one isolated scenario.
    /// <summary>Staff catalog denials never dispatch the query while the authorized control dispatches once.</summary>
    /// <returns>The marked direct-listener assertion task.</returns>
    [Fact]
    public async Task MarkedStaffCatalogDirectDenialsNeverDispatchAndAuthorizedControlDispatchesOnce()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var directory = new ControllableTenantDirectory();
        directory.SetInactive(keycloak.DisabledTenantId);
        var stack = await CommerceStack.StartAsync(keycloak, cancellationToken, tenantDirectoryOverride: directory).ConfigureAwait(true);
        await using var lifetime = stack.ConfigureAwait(true);
        using var orders = new CommerceHttp(stack.OrdersHttpAddress);
        var tenantOne = keycloak.TenantOneId;
        var tenantTwo = keycloak.TenantTwoId;
        var disabled = keycloak.DisabledTenantId;
        var tenantOnePath = TenantCatalogPath(tenantOne.ToString("D"));
        var tenantTwoPath = TenantCatalogPath(tenantTwo.ToString("D"));
        var connection = stack.Postgres.Orders.ConnectionString;
        var issuer = CommerceStaffGrants.Issuer(keycloak);

        var noRolePrimary = await keycloak.StaffTokenWithoutRolesAsync(cancellationToken).ConfigureAwait(true);
        var readPrimary = await keycloak.StaffTokenAsync(keycloak.StaffReadOnly, cancellationToken).ConfigureAwait(true);
        var decidePrimary = await keycloak.StaffTokenAsync(keycloak.StaffDecideOnly, cancellationToken).ConfigureAwait(true);
        var wrongResourcePrimary = await keycloak.StaffTokenWrongResourceAsync(cancellationToken).ConfigureAwait(true);
        var readOrders = await CommerceFlow.AdminOrdersTokenAsync(keycloak, readPrimary, cancellationToken).ConfigureAwait(true);
        var noRoleOrders = await CommerceFlow.AdminOrdersTokenAsync(keycloak, noRolePrimary, cancellationToken).ConfigureAwait(true);
        var decideOrders = await CommerceFlow.AdminOrdersTokenAsync(keycloak, decidePrimary, cancellationToken).ConfigureAwait(true);
        var umaOrders = await CommerceFlow.AdminOrdersTokenAsync(keycloak, wrongResourcePrimary, cancellationToken).ConfigureAwait(true);

        ResourceRoles(decideOrders, CommerceAuth.OrdersHttpAudience).ShouldContain(CommerceAuth.OrdersDecidePermission, StringComparer.Ordinal);
        ResourceRoles(decideOrders, CommerceAuth.OrdersHttpAudience).ShouldNotContain(CommerceAuth.OrdersReadPermission, StringComparer.Ordinal);
        ResourceRoles(umaOrders, CommerceAuth.OrdersHttpAudience).ShouldContain(CommerceAuth.OrdersReadPermission, StringComparer.Ordinal);
        RealmRoles(umaOrders).ShouldNotContain(CommerceAuth.OrdersReadPermission, StringComparer.Ordinal);
        ResourceRoles(readOrders, CommerceAuth.OrdersHttpAudience).ShouldContain(CommerceAuth.OrdersReadPermission, StringComparer.Ordinal);

        // 401: missing credentials cannot reach grant resolution, directory lookup or dispatch.
        var (unauthenticated, unauthenticatedMarker) = await stack.CatalogDispatch.SendMarkedAsync(
            orders,
            HttpMethod.Get,
            tenantOnePath,
            token: null,
            body: null,
            cancellationToken).ConfigureAwait(true);
        AssertMarkedCatalogProblem(
            unauthenticated,
            unauthenticatedMarker,
            HttpStatusCode.Unauthorized,
            CommerceErrorCodes.Unauthenticated,
            "unauthenticated");

        // 400: an authorized malformed tenant UUID fails admission before directory lookup or dispatch.
        var (malformed, malformedMarker) = await stack.CatalogDispatch.SendMarkedAsync(
            orders,
            HttpMethod.Get,
            "/v1/admin/commerce/tenants/not-a-uuid/catalog",
            readOrders,
            body: null,
            cancellationToken).ConfigureAwait(true);
        AssertMarkedCatalogProblem(
            malformed,
            malformedMarker,
            HttpStatusCode.BadRequest,
            CommerceErrorCodes.InvalidRequest,
            "malformed tenant UUID");

        // Role denial: authenticated staff lacks the read role for this route.
        var (roleDenied, roleMarker) = await stack.CatalogDispatch.SendMarkedAsync(
            orders,
            HttpMethod.Get,
            tenantOnePath,
            decideOrders,
            body: null,
            cancellationToken).ConfigureAwait(true);
        AssertMarkedCatalogDenied(roleDenied, roleMarker, "missing read role");

        // No-role denial: no staff role satisfies the route policy.
        var (noRoleDenied, noRoleMarker) = await stack.CatalogDispatch.SendMarkedAsync(
            orders,
            HttpMethod.Get,
            tenantOnePath,
            noRoleOrders,
            body: null,
            cancellationToken).ConfigureAwait(true);
        AssertMarkedCatalogDenied(noRoleDenied, noRoleMarker, "no staff role");

        // UMA denial: StaffWrongResource is presented directly to Orders with the client role but no realm role.
        var (umaDenied, umaMarker) = await stack.CatalogDispatch.SendMarkedAsync(
            orders,
            HttpMethod.Get,
            tenantOnePath,
            umaOrders,
            body: null,
            cancellationToken).ConfigureAwait(true);
        AssertMarkedCatalogDenied(umaDenied, umaMarker, "UMA denial");
        directory.Calls(tenantOne).ShouldBe(0);
        directory.Calls(tenantTwo).ShouldBe(0);

        // Wrong tenant grant: the read assignment exists only for tenant one after revoking tenant two.
        _ = await CommerceStaffGrants.RevokeAsync(
            connection,
            issuer,
            keycloak.StaffReadOnly.SubjectId,
            tenantTwo,
            CommerceAuth.OrdersReadPermission,
            cancellationToken).ConfigureAwait(true);
        var (wrongTenant, wrongTenantMarker) = await stack.CatalogDispatch.SendMarkedAsync(
            orders,
            HttpMethod.Get,
            tenantTwoPath,
            readOrders,
            body: null,
            cancellationToken).ConfigureAwait(true);
        AssertMarkedCatalogDenied(wrongTenant, wrongTenantMarker, "wrong tenant grant");

        // Wrong permission grant: the subject retains the read role, but only a decide assignment exists.
        _ = await CommerceStaffGrants.RevokeAsync(
            connection,
            issuer,
            keycloak.StaffReadOnly.SubjectId,
            tenantOne,
            CommerceAuth.OrdersReadPermission,
            cancellationToken).ConfigureAwait(true);
        _ = await CommerceStaffGrants.GrantAsync(
            connection,
            issuer,
            keycloak.StaffReadOnly.SubjectId,
            tenantOne,
            CommerceAuth.OrdersDecidePermission,
            cancellationToken).ConfigureAwait(true);
        var (wrongPermission, wrongPermissionMarker) = await stack.CatalogDispatch.SendMarkedAsync(
            orders,
            HttpMethod.Get,
            tenantOnePath,
            readOrders,
            body: null,
            cancellationToken).ConfigureAwait(true);
        AssertMarkedCatalogDenied(wrongPermission, wrongPermissionMarker, "wrong permission grant");
        directory.Calls(tenantOne).ShouldBe(0);
        directory.Calls(tenantTwo).ShouldBe(0);

        // Restore the read assignments for active controls and give the inactive tenant a matching assignment.
        (await CommerceStaffGrants.GrantAsync(
            connection,
            issuer,
            keycloak.StaffReadOnly.SubjectId,
            tenantOne,
            CommerceAuth.OrdersReadPermission,
            cancellationToken).ConfigureAwait(true)).ShouldBeTrue();
        (await CommerceStaffGrants.GrantAsync(
            connection,
            issuer,
            keycloak.StaffReadOnly.SubjectId,
            tenantTwo,
            CommerceAuth.OrdersReadPermission,
            cancellationToken).ConfigureAwait(true)).ShouldBeTrue();
        (await CommerceStaffGrants.GrantAsync(
            connection,
            issuer,
            keycloak.StaffReadOnly.SubjectId,
            disabled,
            CommerceAuth.OrdersReadPermission,
            cancellationToken).ConfigureAwait(true)).ShouldBeTrue();

        // Inactive tenant with a matching grant still exercises directory rejection, not grant denial.
        var disabledPath = TenantCatalogPath(disabled.ToString("D"));
        var (inactiveDenied, inactiveMarker) = await stack.CatalogDispatch.SendMarkedAsync(
            orders,
            HttpMethod.Get,
            disabledPath,
            readOrders,
            body: null,
            cancellationToken).ConfigureAwait(true);
        AssertMarkedCatalogDenied(inactiveDenied, inactiveMarker, "inactive tenant with matching assignment");
        directory.Calls(disabled).ShouldBe(1);

        // 503: an unavailable directory path with an active grant returns a sanitized Problem and no dispatch.
        directory.FailNext(
            tenantOne,
            1,
            static () => new TenantDirectoryUnavailableException("fixture-catalog-directory-outage"));
        var (directoryUnavailable, directoryUnavailableMarker) = await stack.CatalogDispatch.SendMarkedAsync(
            orders,
            HttpMethod.Get,
            tenantOnePath,
            readOrders,
            body: null,
            cancellationToken).ConfigureAwait(true);
        AssertMarkedCatalogProblem(
            directoryUnavailable,
            directoryUnavailableMarker,
            HttpStatusCode.ServiceUnavailable,
            CommerceErrorCodes.DependencyUnavailable,
            "directory unavailable");
        directoryUnavailable.Body.ShouldNotContain("fixture-catalog-directory-outage", Case.Insensitive);
        directory.Calls(tenantOne).ShouldBe(1);

        // Authorized controls: one real query dispatch per active tenant, with tenant-specific offers.
        var (tenantOneResponse, tenantOneMarker) = await stack.CatalogDispatch.SendMarkedAsync(
            orders,
            HttpMethod.Get,
            tenantOnePath,
            readOrders,
            body: null,
            cancellationToken).ConfigureAwait(true);
        tenantOneResponse.Status.ShouldBe(HttpStatusCode.OK, tenantOneResponse.Body);
        tenantOneMarker.Dispatches.ShouldBe(1);
        directory.Calls(tenantOne).ShouldBe(3);
        var tenantOneOffers = tenantOneResponse.Json()["offers"]!.AsArray();
        tenantOneOffers.Count.ShouldBe(2);
        tenantOneOffers.ShouldContain(offer =>
            string.Equals((string?)offer!["offerId"], CommerceTestConfiguration.DedicatedOfferId, StringComparison.Ordinal)
            && string.Equals((string?)offer["productFamilyId"], CommerceTestConfiguration.FixtureProductFamilyId, StringComparison.Ordinal)
            && string.Equals((string?)offer["tier"], "dedicated", StringComparison.Ordinal));
        tenantOneOffers.ShouldContain(offer =>
            string.Equals((string?)offer!["offerId"], CommerceTestConfiguration.SharedOfferId, StringComparison.Ordinal)
            && string.Equals((string?)offer["productFamilyId"], CommerceTestConfiguration.FixtureProductFamilyId, StringComparison.Ordinal));

        var (tenantTwoResponse, tenantTwoMarker) = await stack.CatalogDispatch.SendMarkedAsync(
            orders,
            HttpMethod.Get,
            tenantTwoPath,
            readOrders,
            body: null,
            cancellationToken).ConfigureAwait(true);
        tenantTwoResponse.Status.ShouldBe(HttpStatusCode.OK, tenantTwoResponse.Body);
        tenantTwoMarker.Dispatches.ShouldBe(1);
        directory.Calls(tenantTwo).ShouldBe(2);
        var tenantTwoOffer = tenantTwoResponse.Json()["offers"]!.AsArray().ShouldHaveSingleItem()!;
        tenantTwoOffer["offerId"]!.GetValue<string>().ShouldBe(CommerceTestConfiguration.SharedOfferId);
        tenantTwoOffer["productFamilyId"]!.GetValue<string>().ShouldBe(CommerceTestConfiguration.FixtureProductFamilyId);

        // Confirmed revocation takes effect on the next grant evaluation of the same raw token.
        _ = await CommerceStaffGrants.RevokeAsync(
            connection,
            issuer,
            keycloak.StaffReadOnly.SubjectId,
            tenantOne,
            CommerceAuth.OrdersReadPermission,
            cancellationToken).ConfigureAwait(true);
        var (revoked, revokedMarker) = await stack.CatalogDispatch.SendMarkedAsync(
            orders,
            HttpMethod.Get,
            tenantOnePath,
            readOrders,
            body: null,
            cancellationToken).ConfigureAwait(true);
        AssertMarkedCatalogDenied(revoked, revokedMarker, "same-token revoked grant");
        directory.Calls(tenantOne).ShouldBe(3);
    }
#pragma warning restore MA0051

#pragma warning disable MA0051 // The direct and proxied Problem assertions share one fixture-owned dependency failure.
    /// <summary>Wrapped cache, typed directory, I/O, Keycloak and wrapped database failures return matching sanitized 503 Problems at Orders and Admin.</summary>
    /// <returns>The dependency-failure Problem assertions.</returns>
    [Fact]
    public async Task StaffCatalogDirectoryFailureReturnsSanitizedProblemAtOrdersAndAdmin()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var failingDirectory = new FailingTenantDirectory();
        var stack = await CommerceStack.StartAsync(keycloak, cancellationToken, tenantDirectoryOverride: failingDirectory).ConfigureAwait(true);
        await using var lifetime = stack.ConfigureAwait(true);
        var staffToken = await keycloak.StaffTokenAsync(keycloak.StaffFull, cancellationToken).ConfigureAwait(true);
        var path = TenantCatalogPath(keycloak.TenantOneId.ToString("D"));
        using var orders = new CommerceHttp(stack.OrdersHttpAddress);
        using var admin = new CommerceHttp(stack.AdminGatewayAddress);

        foreach (var (label, configure, marker) in new (string Label, Action Configure, string Marker)[]
        {
            ("wrapped cache", failingDirectory.UseWrappedCache, "fixture-cache-failure"),
            ("typed directory", failingDirectory.UseDirectoryUnavailable, "fixture-directory-unavailable"),
            ("plain I/O", failingDirectory.UseIoFailure, "fixture-io-failure"),
            ("wrapped I/O", failingDirectory.UseWrappedIoFailure, "fixture-wrapped-io-failure"),
            ("Keycloak connection", failingDirectory.UseConnectionFailure, "fixture-keycloak-connection"),
            ("Keycloak client timeout", failingDirectory.UseClientTimeout, "fixture-keycloak-timeout"),
            ("Keycloak upstream unavailable", failingDirectory.UseUpstreamUnavailable, "fixture-keycloak-upstream"),
            ("wrapped database", failingDirectory.UseWrappedDatabaseFailure, "fixture-wrapped-db-failure"),
        })
        {
            configure();
            var staffOrdersToken = await CommerceFlow.AdminOrdersTokenAsync(keycloak, staffToken, cancellationToken).ConfigureAwait(true);
            var direct = await orders.GetAsync(path, staffOrdersToken, cancellationToken).ConfigureAwait(true);
            AssertSanitizedUnavailable(direct, "direct Orders " + label, marker);
            var proxied = await admin.GetAsync(path, staffToken, cancellationToken).ConfigureAwait(true);
            AssertSanitizedUnavailable(proxied, "Admin proxy " + label, marker);
            AssertSameProblem(direct, proxied, label);
        }

        // Caller cancellation is preserved through wrappers, an unrelated cancellation is not an outage,
        // and an authoritative inactive directory remains false rather than unavailable.
        failingDirectory.UseCancellation();
        await using (var scope = stack.Orders.Application.Services.CreateAsyncScope())
        {
            var directory = scope.ServiceProvider.GetRequiredService<ITenantDirectory>();
            using var canceled = new CancellationTokenSource();
            await canceled.CancelAsync().ConfigureAwait(true);
            var cancellation = await Should.ThrowAsync<OperationCanceledException>(
                () => directory.IsActiveAsync(keycloak.TenantOneId.ToString("D"), canceled.Token)).ConfigureAwait(true);
            cancellation.ShouldNotBeOfType<TenantDirectoryUnavailableException>();
            failingDirectory.UseWrappedCancellation();
            var wrappedCancellation = await Should.ThrowAsync<OperationCanceledException>(
                () => directory.IsActiveAsync(keycloak.TenantOneId.ToString("D"), canceled.Token)).ConfigureAwait(true);
            wrappedCancellation.ShouldNotBeOfType<TenantDirectoryUnavailableException>();
            wrappedCancellation.CancellationToken.ShouldBe(canceled.Token);
            failingDirectory.UseUnrelatedCancellation();
            var unrelatedCancellation = await Should.ThrowAsync<OperationCanceledException>(
                () => directory.IsActiveAsync(keycloak.TenantOneId.ToString("D"), cancellationToken)).ConfigureAwait(true);
            unrelatedCancellation.ShouldNotBeOfType<TenantDirectoryUnavailableException>();
            failingDirectory.UseInactive();
            (await directory.IsActiveAsync(keycloak.TenantOneId.ToString("D"), cancellationToken).ConfigureAwait(true)).ShouldBeFalse();
        }

        failingDirectory.UseUnrelatedCancellation();
        var staffOrdersTokenAfter = await CommerceFlow.AdminOrdersTokenAsync(keycloak, staffToken, cancellationToken).ConfigureAwait(true);
        var unrelated = await orders.GetAsync(path, staffOrdersTokenAfter, cancellationToken).ConfigureAwait(true);
        unrelated.Status.ShouldBe(HttpStatusCode.InternalServerError, unrelated.Body);
        unrelated.Body.ShouldNotContain("fixture-unrelated-cancellation", Case.Insensitive);

        // A non-outage provider authorization failure is not broadened into a dependency 503.
        failingDirectory.UseUnauthorized();
        var staffOrdersTokenBeforeUnauthorized = await CommerceFlow.AdminOrdersTokenAsync(keycloak, staffToken, cancellationToken).ConfigureAwait(true);
        var unauthorized = await orders.GetAsync(path, staffOrdersTokenBeforeUnauthorized, cancellationToken).ConfigureAwait(true);
        unauthorized.Status.ShouldBe(HttpStatusCode.InternalServerError, unauthorized.Body);
        unauthorized.Body.ShouldNotContain("fixture-keycloak-unauthorized", Case.Insensitive);
        stack.TenantDirectoryOverride.ShouldBeSameAs(failingDirectory);
    }
#pragma warning restore MA0051

    /// <summary>Empty auth, unknown routes and health keep their transport responses alongside public problems.</summary>
    /// <returns>The transport-shape assertion task.</returns>
    [Fact]
    public async Task AuthChallengesAndUnknownRoutesKeepTheirTransportShape()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var stack = await keycloak.StackAsync(cancellationToken).ConfigureAwait(true);
        using var orders = new CommerceHttp(stack.OrdersHttpAddress);
        using var challenge = await orders.Client.GetAsync("/v1/commerce/orders", cancellationToken).ConfigureAwait(true);
        challenge.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        challenge.Headers.WwwAuthenticate.ShouldNotBeEmpty();
        var challengeBody = await challenge.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(true);
        using (var problem = JsonDocument.Parse(challengeBody))
        {
            problem.RootElement.GetProperty("status").GetInt32().ShouldBe(401);
            problem.RootElement.GetProperty("code").GetString().ShouldBe(CommerceErrorCodes.Unauthenticated);
        }

        using var missing = await orders.Client.GetAsync("/v1/commerce/not-a-route", cancellationToken).ConfigureAwait(true);
        missing.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await missing.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(true)).ShouldBeEmpty();

        using var health = await orders.Client.GetAsync("/health/live", cancellationToken).ConfigureAwait(true);
        health.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    private static void AssertSanitizedUnavailable(ApiResponse response, string because, string fixtureMarker)
    {
        response.Status.ShouldBe(HttpStatusCode.ServiceUnavailable, because + " " + response.Body);
        response.MediaType.ShouldBe("application/problem+json", because);
        response.IsProblem().ShouldBeTrue(because + " must return Problem Details");
        response.Code().ShouldBe(CommerceErrorCodes.DependencyUnavailable, because);
        using var problem = JsonDocument.Parse(response.Body);
        problem.RootElement.GetProperty("status").GetInt32().ShouldBe(503, because);
        problem.RootElement.GetProperty("type").GetString().ShouldNotBeNullOrWhiteSpace(because);
        problem.RootElement.GetProperty("title").GetString().ShouldNotBeNullOrWhiteSpace(because);
        response.Body.ShouldNotContain(fixtureMarker, Case.Insensitive);
        response.Body.ShouldNotContain("fixture-directory-failure", Case.Insensitive);
        response.Body.ShouldNotContain("fixture-directory-unavailable", Case.Insensitive);
        response.Body.ShouldNotContain("fixture-cache-failure", Case.Insensitive);
        response.Body.ShouldNotContain("fixture-redis-failure", Case.Insensitive);
        response.Body.ShouldNotContain("fixture-io-failure", Case.Insensitive);
        response.Body.ShouldNotContain("fixture-wrapped-io-failure", Case.Insensitive);
        response.Body.ShouldNotContain("fixture-wrapped-db-failure", Case.Insensitive);
        response.Body.ShouldNotContain("fixture-inner-failure", Case.Insensitive);
        response.Body.ShouldNotContain("fixture-keycloak-connection", Case.Insensitive);
        response.Body.ShouldNotContain("fixture-keycloak-timeout", Case.Insensitive);
        response.Body.ShouldNotContain("fixture-keycloak-upstream", Case.Insensitive);
        response.Body.ShouldNotContain(CommerceTestConfiguration.SharedOfferId, Case.Insensitive);
    }

    private static void AssertSameProblem(ApiResponse direct, ApiResponse proxied, string because)
    {
        var directProblem = JsonNode.Parse(direct.Body).ShouldNotBeNull().AsObject();
        var proxiedProblem = JsonNode.Parse(proxied.Body).ShouldNotBeNull().AsObject();
        var directTraceId = directProblem["traceId"]?.GetValue<string>();
        var proxiedTraceId = proxiedProblem["traceId"]?.GetValue<string>();
        if (directTraceId is not null || proxiedTraceId is not null)
        {
            directTraceId.ShouldNotBeNullOrWhiteSpace(because + " direct trace id");
            proxiedTraceId.ShouldNotBeNullOrWhiteSpace(because + " proxied trace id");
            string.Equals(directTraceId, proxiedTraceId, StringComparison.Ordinal).ShouldBeFalse(because + " responses must retain independent trace ids");
            _ = directProblem.Remove("traceId");
            _ = proxiedProblem.Remove("traceId");
        }

        JsonNode.DeepEquals(directProblem, proxiedProblem).ShouldBeTrue(
            because + " direct and proxied public problem fields must match: direct=" + direct.Body + " proxied=" + proxied.Body);
    }

    private static void AssertMarkedCatalogDenied(
        ApiResponse response,
        CommerceCatalogDispatchWitness.DispatchMarker marker,
        string because) =>
        AssertMarkedCatalogProblem(response, marker, HttpStatusCode.Forbidden, CommerceErrorCodes.Forbidden, because);

    private static void AssertMarkedCatalogProblem(
        ApiResponse response,
        CommerceCatalogDispatchWitness.DispatchMarker marker,
        HttpStatusCode status,
        string code,
        string because)
    {
        response.Status.ShouldBe(status, because + " " + response.Body);
        response.MediaType.ShouldBe("application/problem+json", because);
        response.IsProblem().ShouldBeTrue(because + " must return Problem Details");
        response.Code().ShouldBe(code, because);
        response.Body.ShouldNotContain(CommerceTestConfiguration.SharedOfferId, Case.Insensitive);
        response.Body.ShouldNotContain(CommerceTestConfiguration.DedicatedOfferId, Case.Insensitive);
        marker.Dispatches.ShouldBe(0, because + " must not dispatch GetAdminCatalogQuery");
    }

#pragma warning disable SA1202, SA1204 // Public scenarios and static helpers sit beside the private scenarios that use them.
    private static async Task<DenialScenario> PrepareScenarioAsync(
        CommerceKeycloakFixture keycloak,
        CommerceStack stack,
        CommerceHttp customer,
        CommerceHttp admin,
        string customerToken,
        string staffToken,
        CancellationToken cancellationToken)
    {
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
        var paidEvent = "evt_same_realm_" + staffTarget.OrderId.ToString("N");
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
            licenseOrder,
            licenseDocument,
            desiredRevision,
            staffTarget,
            checked((uint)staffTargetRevisionValue));
    }

    private static async Task<Checkout> CreatePaidTargetAsync(
        DenialScenario scenario,
        CommerceHttp customer,
        string customerToken,
        string eventPrefix,
        CancellationToken cancellationToken)
    {
        var target = await CommerceFlow.CreatePayableOrderAsync(
            scenario.Stack,
            customer,
            customerToken,
            CommerceTestConfiguration.SharedOfferId,
            [],
            cancellationToken).ConfigureAwait(true);
        scenario.Stack.Stripe.MarkPaid(target.OrderId, scenario.Stack.Stripe.Now.AddMonths(1));
        var paidEvent = eventPrefix + target.OrderId.ToString("N");
        await CommerceFlow.WebhookAsync(
            scenario.Stack,
            paidEvent,
            "checkout.session.completed",
            target.OrderId,
            "checkout.session",
            cancellationToken).ConfigureAwait(true);
        await CommerceFlow.WaitReceiptCompletedAsync(scenario.Stack, paidEvent, cancellationToken).ConfigureAwait(true);
        await CommerceFlow.WaitPaymentAsync(scenario.Stack, target.OrderId, cancellationToken).ConfigureAwait(true);
        return target;
    }

#pragma warning disable MA0051 // The five ordered gateway operations read as one acceptance proof.
    private static async Task AssertAllStaffRoutesAuthorizedAsync(
        DenialScenario scenario,
        Checkout evidenceTarget,
        string staffToken,
        CancellationToken cancellationToken)
    {
        var tenant = scenario.Keycloak.TenantOneId;
        var tenantOrdersPath = TenantOrdersPath(tenant.ToString("D"));

        // listAdminCommerceOrders and getAdminCommerceOrder through the real admin edge.
        var list = await scenario.Admin.GetAsync(tenantOrdersPath, staffToken, cancellationToken).ConfigureAwait(true);
        list.Status.ShouldBe(HttpStatusCode.OK, list.Body);
        _ = list.Json()["items"].ShouldNotBeNull();
        var catalog = await scenario.Admin.GetAsync(TenantCatalogPath(tenant.ToString("D")), staffToken, cancellationToken).ConfigureAwait(true);
        catalog.Status.ShouldBe(HttpStatusCode.OK, catalog.Body);
        catalog.Json()["offers"]!.AsArray().ShouldContain(offer =>
            string.Equals((string?)offer!["offerId"], CommerceTestConfiguration.SharedOfferId, StringComparison.Ordinal)
            && string.Equals((string?)offer["productFamilyId"], CommerceTestConfiguration.FixtureProductFamilyId, StringComparison.Ordinal));
        _ = await CommerceFlow.AdminOrderAsync(
            scenario.Admin,
            staffToken,
            tenant,
            scenario.LicenseOrder.OrderId,
            cancellationToken).ConfigureAwait(true);

        // decideAdminCommerceOrder and recordAdminPlacementEvidence, including their detail reads.
        var approved = await CommerceFlow.ApproveAsync(
            scenario.Stack,
            scenario.Admin,
            staffToken,
            tenant,
            evidenceTarget.OrderId,
            "role-matrix-approval",
            cancellationToken).ConfigureAwait(true);
        string.Equals((string?)approved["approval"]!["status"], "approved", StringComparison.Ordinal).ShouldBeTrue();
        var evidence = await CommerceFlow.RecordEvidenceAsync(
            scenario.Stack,
            scenario.Admin,
            staffToken,
            tenant,
            evidenceTarget.OrderId,
            evidenceTarget.SubscriptionId,
            "shared",
            "role-matrix-evidence-" + evidenceTarget.OrderId.ToString("N"),
            cancellationToken).ConfigureAwait(true);
        string.Equals((string?)evidence["fulfillment"]!["status"], "verifying", StringComparison.Ordinal).ShouldBeTrue();
    }
#pragma warning restore MA0051

    private static void AssertPrimaryStaffTokenWithRoles(
        string token,
        CommerceKeycloakFixture keycloak,
        string subjectId,
        params string[] roles)
    {
        var parsed = new JsonWebToken(token);
        parsed.Issuer.ShouldBe(keycloak.Issuer.AbsoluteUri.TrimEnd('/'));
        parsed.Audiences.ShouldContain(CommerceAuth.CommerceAdminGatewayAudience, StringComparer.Ordinal);
        parsed.Azp.ShouldBe(CommerceAuth.AdminWebClientId);
        parsed.Subject.ShouldBe(subjectId);
        AssertExactResourceRoles(token, CommerceAuth.CommerceAdminGatewayAudience, roles);
    }

    private static void AssertExchangedHttpTokenWithRoles(
        string token,
        CommerceKeycloakFixture keycloak,
        string subjectId,
        params string[] roles)
    {
        var parsed = new JsonWebToken(token);
        parsed.Issuer.ShouldBe(keycloak.Issuer.AbsoluteUri.TrimEnd('/'));
        parsed.Audiences.ShouldContain(CommerceAuth.OrdersHttpAudience, StringComparer.Ordinal);
        parsed.Azp.ShouldBe(CommerceAuth.AdminEdgeClientId);
        parsed.Subject.ShouldBe(subjectId);
        AssertExactResourceRoles(token, CommerceAuth.OrdersHttpAudience, roles);
    }

    private static async Task AssertEdgeOperationRoleDeniedAsync(
        DenialScenario scenario,
        CommerceBoundaryObserver observed,
        string token,
        OperationCall call,
        CancellationToken cancellationToken)
    {
        var stack = scenario.Stack;
        var tenant = scenario.Keycloak.TenantOneId;
        var path = call.Path;

        // A bypass at the edge would resolve the directory or reach Orders; invalidating first keeps
        // that lookup observable instead of serving a warm cache.
        await InvalidateTenantAsync(stack.Orders, tenant, cancellationToken).ConfigureAwait(true);
        var before = observed.Counts(stack);
        var sideEffects = await CaptureSideEffectsAsync(scenario, observed, cancellationToken).ConfigureAwait(true);
        var ordersReadsBefore = stack.OrdersStoreReads.Sequence;
        var licensingReadsBefore = stack.LicensingStoreReads.Sequence;
        var ordersHttpBefore = observed.ServerCount(stack.OrdersHttpAddress.Port, path);
        var started = DateTime.UtcNow;
        var denied = await scenario.Admin.SendAsync(call.Method, path, token, call.Body, cancellationToken).ConfigureAwait(true);
        AssertForbidden(denied, "wrong-operation staff ingress " + path);
        var roots = await observed.WaitForServerRootsAsync(stack.AdminGatewayAddress.Port, path, started, cancellationToken).ConfigureAwait(true);
        var after = observed.Counts(stack);

        (after.TokenExchange - before.TokenExchange).ShouldBe(0, "A wrong-operation staff ingress performed a token exchange: " + path);
        (observed.ServerCount(stack.OrdersHttpAddress.Port, path) - ordersHttpBefore).ShouldBe(0, "A wrong-operation staff ingress reached the Orders HTTP listener: " + path);
        (after.Directory - before.Directory).ShouldBe(0, "A wrong-operation staff ingress resolved a tenant directory: " + path);
        (after.GrpcOrders - before.GrpcOrders).ShouldBe(0, "A wrong-operation staff ingress made an Orders gRPC call: " + path);
        (after.GrpcLicensing - before.GrpcLicensing).ShouldBe(0, "A wrong-operation staff ingress made a Licensing gRPC call: " + path);
        observed.HasServiceSideDescendant(roots, IsTokenExchange).ShouldBeFalse("The edge exchanged before rejecting the operation role: " + path);
        observed.HasServiceSideDescendant(roots, observation => IsHttpTo(observation, stack.OrdersHttpAddress)).ShouldBeFalse("The edge forwarded before rejecting the operation role: " + path);
        observed.HasServiceSideDescendant(roots, observation => IsServer(observation, stack.OrdersHttpAddress.Port, path)).ShouldBeFalse("The Orders listener accepted a wrong-role request: " + path);
        stack.OrdersStoreReads
            .CorrelatedReads(ordersReadsBefore, scenario.StaffTarget.OrderId)
            .ShouldBeEmpty("A wrong-operation staff ingress read the Orders store: " + path);
        stack.LicensingStoreReads
            .CorrelatedReads(licensingReadsBefore, scenario.StaffTarget.OrderId)
            .ShouldBeEmpty("A wrong-operation staff ingress read the Licensing store: " + path);
        await AssertNoSideEffectsAsync(scenario, observed, sideEffects, [call.Handler], cancellationToken).ConfigureAwait(true);
    }

    private static async Task AssertDirectOperationRoleDeniedAsync(
        DenialScenario scenario,
        CommerceBoundaryObserver observed,
        CommerceHttp orders,
        string token,
        OperationCall call,
        CancellationToken cancellationToken)
    {
        var stack = scenario.Stack;
        var tenant = scenario.Keycloak.TenantOneId;
        var path = call.Path;

        // The exchanged token is valid and authenticated, but its single operation role is not
        // the one this route requires. Orders must reject before parsing or resolving tenantId.
        await InvalidateTenantAsync(stack.Orders, tenant, cancellationToken).ConfigureAwait(true);
        var before = observed.Counts(stack);
        var sideEffects = await CaptureSideEffectsAsync(scenario, observed, cancellationToken).ConfigureAwait(true);
        var ordersReadsBefore = stack.OrdersStoreReads.Sequence;
        var licensingReadsBefore = stack.LicensingStoreReads.Sequence;
        var ordersHttpBefore = observed.ServerCount(stack.OrdersHttpAddress.Port, path);
        var started = DateTime.UtcNow;
        var denied = await orders.SendAsync(call.Method, path, token, call.Body, cancellationToken).ConfigureAwait(true);
        AssertForbidden(denied, "wrong-operation direct Orders request " + path);
        _ = await observed.WaitForServerRootsAsync(stack.OrdersHttpAddress.Port, path, started, cancellationToken).ConfigureAwait(true);
        var after = observed.Counts(stack);

        (observed.ServerCount(stack.OrdersHttpAddress.Port, path) - ordersHttpBefore).ShouldBe(1, "The wrong-operation direct request did not reach Orders: " + path);
        (after.TokenExchange - before.TokenExchange).ShouldBe(0, "A wrong-operation direct request performed a token exchange: " + path);
        (after.Directory - before.Directory).ShouldBe(0, "A wrong-operation direct request resolved a tenant directory: " + path);
        (after.Provider - before.Provider).ShouldBe(0, "A wrong-operation direct request reached the Stripe provider: " + path);
        (after.GrpcOrders - before.GrpcOrders).ShouldBe(0, "A wrong-operation direct request made an Orders gRPC call: " + path);
        (after.GrpcLicensing - before.GrpcLicensing).ShouldBe(0, "A wrong-operation direct request made a Licensing gRPC call: " + path);
        stack.OrdersStoreReads
            .CorrelatedReads(ordersReadsBefore, scenario.StaffTarget.OrderId)
            .ShouldBeEmpty("A wrong-operation direct request read the Orders store: " + path);
        stack.LicensingStoreReads
            .CorrelatedReads(licensingReadsBefore, scenario.StaffTarget.OrderId)
            .ShouldBeEmpty("A wrong-operation direct request read the Licensing store: " + path);
        await AssertNoSideEffectsAsync(scenario, observed, sideEffects, [call.Handler], cancellationToken).ConfigureAwait(true);
    }

#pragma warning disable MA0051 // The ordered positive-control sequence reads better as one acceptance proof.
    private static async Task AssertPrimaryPositiveControlsAsync(
        DenialScenario scenario,
        CommerceBoundaryObserver observed,
        CommerceHttp orders,
        string staffToken,
        string staffOrdersToken,
        CancellationToken cancellationToken)
    {
        var stack = scenario.Stack;
        var tenant = scenario.Keycloak.TenantOneId;
        var tenantOrdersPath = TenantOrdersPath(tenant.ToString("D"));

        // The edge observer is live: a correctly authorized staff call performs one exchange and one forward.
        var tokenExchangesBefore = observed.TokenExchangeCount();
        var ordersServerBefore = observed.ServerCount(stack.OrdersHttpAddress.Port, tenantOrdersPath);
        var edgeStarted = DateTime.UtcNow;
        var listed = await scenario.Admin.GetAsync(tenantOrdersPath, staffToken, cancellationToken).ConfigureAwait(true);
        listed.Status.ShouldBe(HttpStatusCode.OK, listed.Body);
        var edgeRoots = await observed.WaitForServerRootsAsync(stack.AdminGatewayAddress.Port, tenantOrdersPath, edgeStarted, cancellationToken).ConfigureAwait(true);
        (observed.TokenExchangeCount() - tokenExchangesBefore).ShouldBe(1, "Only the gateway should exchange a token. Orders requests a UMA decision.");
        (observed.ServerCount(stack.OrdersHttpAddress.Port, tenantOrdersPath) - ordersServerBefore).ShouldBeGreaterThan(0, "The Orders-forward observer was not live.");
        observed.HasServiceSideDescendant(edgeRoots, IsTokenExchange).ShouldBeTrue("The authorized admin request did not exchange its ingress token.");
        observed.HasServiceSideDescendant(edgeRoots, observation => IsHttpTo(observation, stack.OrdersHttpAddress)).ShouldBeTrue("The authorized admin request did not reach the Orders HTTP listener.");

        // The directory observer is live: resolving a just-invalidated tenant performs the real Keycloak lookup.
        await InvalidateTenantAsync(stack.Orders, tenant, cancellationToken).ConfigureAwait(true);
        var directoryBefore = observed.DirectoryRequestCount();
        var directStarted = DateTime.UtcNow;
        var directAdmin = await CommerceFlow.AdminOrderAsync(orders, staffOrdersToken, tenant, scenario.LicenseOrder.OrderId, cancellationToken).ConfigureAwait(true);
        string.Equals((string?)directAdmin["status"], "active", StringComparison.Ordinal).ShouldBeTrue();
        _ = await observed.WaitForServerRootsAsync(stack.OrdersHttpAddress.Port, CommerceFlow.AdminPath(tenant, scenario.LicenseOrder.OrderId), directStarted, cancellationToken).ConfigureAwait(true);
        (observed.DirectoryRequestCount() - directoryBefore).ShouldBeGreaterThan(0, "The tenant-directory observer was not live.");
        var directCatalog = await orders.GetAsync(TenantCatalogPath(tenant.ToString("D")), staffOrdersToken, cancellationToken).ConfigureAwait(true);
        directCatalog.Status.ShouldBe(HttpStatusCode.OK, directCatalog.Body);
        directCatalog.Json()["offers"]!.AsArray().ShouldContain(offer =>
            string.Equals((string?)offer!["offerId"], CommerceTestConfiguration.SharedOfferId, StringComparison.Ordinal)
            && string.Equals((string?)offer["productFamilyId"], CommerceTestConfiguration.FixtureProductFamilyId, StringComparison.Ordinal));

        // The private handler and downstream gRPC observers are live on fully authorized calls.
        // Wolverine dispatches the handler on its own activity trace, so handler-side observations are
        // scoped by the awaited request window (and by the handler execution counters) rather than by
        // trace ancestry.
        var licensingWorkloadToken = await CommerceFlow.LicensingWorkloadTokenAsync(scenario.Keycloak, cancellationToken).ConfigureAwait(true);
        await InvalidateTenantAsync(stack.Orders, tenant, cancellationToken).ConfigureAwait(true);
        var entitlementDirectoryBefore = observed.DirectoryRequestCount();
        var entitlementStarted = DateTime.UtcNow;
        var entitlementReads = stack.OrdersStoreReads.Sequence;
        (await CommerceFlow.CheckEntitlementAsync(
            stack,
            licensingWorkloadToken,
            tenant,
            scenario.LicenseOrder.OrderId,
            scenario.LicenseOrder.SubscriptionId,
            scenario.DesiredRevision,
            cancellationToken).ConfigureAwait(true)).ShouldBeTrue();
        _ = await observed.WaitForServerRootsAsync(stack.OrdersAddress.Port, OrdersEntitlementPath, entitlementStarted, cancellationToken).ConfigureAwait(true);
        (observed.DirectoryRequestCount() - entitlementDirectoryBefore).ShouldBeGreaterThan(0, "The entitlement positive control did not resolve tenant metadata.");
        stack.OrdersStoreReads
            .CorrelatedReads(entitlementReads, scenario.LicenseOrder.OrderId, CommerceStoreReadObserver.OrdersTable)
            .ShouldNotBeEmpty("The authorized entitlement check did not read the authoritative Orders store.");

        var ordersWorkloadToken = await CommerceFlow.WorkloadTokenAsync(scenario.Keycloak, cancellationToken).ConfigureAwait(true);
        await InvalidateTenantAsync(stack.Licensing, tenant, cancellationToken).ConfigureAwait(true);
        var downCallsBefore = observed.OrdersServiceCallCount(stack);
        var licenseDirectoryBefore = observed.DirectoryRequestCount();
        var licenseStarted = DateTime.UtcNow;
        var licenseReads = stack.LicensingStoreReads.Sequence;
        var currentLicense = await CommerceFlow.GetCurrentLicenseWithTokenAsync(
            stack,
            ordersWorkloadToken,
            tenant,
            scenario.LicenseOrder.OrderId,
            scenario.LicenseOrder.SubscriptionId,
            scenario.DesiredRevision,
            cancellationToken).ConfigureAwait(true);
        _ = currentLicense.License.ShouldNotBeNull();
        _ = await observed.WaitForServerRootsAsync(stack.LicensingAddress.Port, LicensingReadPath, licenseStarted, cancellationToken).ConfigureAwait(true);
        (observed.OrdersServiceCallCount(stack) - downCallsBefore).ShouldBeGreaterThan(0, "The Licensing-to-Orders gRPC observer was not live.");
        (observed.DirectoryRequestCount() - licenseDirectoryBefore).ShouldBeGreaterThan(0, "The license positive control did not resolve tenant metadata.");
        stack.LicensingStoreReads
            .CorrelatedReads(licenseReads, scenario.LicenseOrder.OrderId, CommerceStoreReadObserver.LicenseGenerationsTable)
            .ShouldNotBeEmpty("The authorized license read did not read the licensing generation store.");
        stack.LicensingStoreReads
            .CorrelatedReads(licenseReads, scenario.LicenseOrder.OrderId, CommerceStoreReadObserver.LicenseGrantsTable)
            .ShouldNotBeEmpty("The authorized license read did not read the licensing grant store.");

        await InvalidateTenantAsync(stack.Licensing, tenant, cancellationToken).ConfigureAwait(true);
        var verifyDirectoryBefore = observed.DirectoryRequestCount();
        var verifyStarted = DateTime.UtcNow;
        var verifyReads = stack.LicensingStoreReads.Sequence;
        var verified = await CommerceFlow.VerifyWithTokenAsync(
            stack,
            ordersWorkloadToken,
            scenario.LicenseDocument,
            tenant,
            scenario.LicenseOrder.SubscriptionId,
            cancellationToken).ConfigureAwait(true);
        verified.Valid.ShouldBeTrue();
        _ = await observed.WaitForServerRootsAsync(stack.LicensingAddress.Port, LicensingVerifyPath, verifyStarted, cancellationToken).ConfigureAwait(true);
        (observed.DirectoryRequestCount() - verifyDirectoryBefore).ShouldBeGreaterThan(0, "The verification positive control did not resolve tenant metadata.");
        stack.LicensingStoreReads
            .CorrelatedReads(verifyReads, scenario.LicenseOrder.OrderId, CommerceStoreReadObserver.LicenseGenerationsTable)
            .ShouldNotBeEmpty("The authorized verification did not read the licensing generation store.");
        stack.LicensingStoreReads
            .CorrelatedReads(verifyReads, scenario.LicenseOrder.OrderId, CommerceStoreReadObserver.LicenseGrantsTable)
            .ShouldNotBeEmpty("The authorized verification did not read the licensing grant store.");

        await BoundedWait.UntilAsync(
            _ => Task.FromResult(AllHandlers.All(handler => observed.HandlerCount(handler) > 0)),
            TimeSpan.FromSeconds(10),
            "The positive-control handler activities were not observed.",
            cancellationToken).ConfigureAwait(true);
        observed.ProviderRequestCount(stack.Stripe.BaseUrl).ShouldBeGreaterThan(0, "The Stripe provider observer was not live.");
    }
#pragma warning restore MA0051

    private static async Task AssertIngressWithoutRolesDeniedAsync(
        DenialScenario scenario,
        CommerceBoundaryObserver observed,
        string noRoleToken,
        CancellationToken cancellationToken)
    {
        var stack = scenario.Stack;
        var tenant = scenario.Keycloak.TenantOneId;
        var tenantOrdersPath = TenantOrdersPath(tenant.ToString("D"));
        var orderPath = tenantOrdersPath + "/" + scenario.StaffTarget.OrderId.ToString("D");
        var calls = new (HttpMethod Method, string Path, JsonObject? Body, string Handler)[]
        {
            (HttpMethod.Get, tenantOrdersPath, null, ListAdminHandler),
            (HttpMethod.Get, TenantCatalogPath(tenant.ToString("D")), null, CatalogHandler),
            (HttpMethod.Get, orderPath, null, AdminDetailHandler),
            (HttpMethod.Post, orderPath + "/decision", new JsonObject
            {
                ["decision"] = "reject",
                ["reason"] = "same-realm-roleless-denied",
                ["expectedRevision"] = scenario.StaffTargetRevision,
            }, DecideHandler),
            (HttpMethod.Post, orderPath + "/placement-evidence", new JsonObject
            {
                ["placementId"] = CommerceTestConfiguration.SharedPlacementId.ToString("D"),
                ["evidenceReference"] = "same-realm-roleless-denied",
                ["expectedRevision"] = scenario.StaffTargetRevision,
            }, PlacementHandler),
        };

        foreach (var call in calls)
        {
            var before = observed.Counts(stack);
            var ordersServerBefore = observed.ServerCount(stack.OrdersHttpAddress.Port, call.Path);
            var sideEffects = await CaptureSideEffectsAsync(scenario, observed, cancellationToken).ConfigureAwait(true);
            var ordersReadsBefore = stack.OrdersStoreReads.Sequence;
            var licensingReadsBefore = stack.LicensingStoreReads.Sequence;
            var started = DateTime.UtcNow;
            var denied = await scenario.Admin.SendAsync(call.Method, call.Path, noRoleToken, call.Body, cancellationToken).ConfigureAwait(true);
            AssertForbidden(denied, "roleless staff ingress " + call.Path);
            var roots = await observed.WaitForServerRootsAsync(stack.AdminGatewayAddress.Port, call.Path, started, cancellationToken).ConfigureAwait(true);
            var after = observed.Counts(stack);

            stack.OrdersStoreReads
                .CorrelatedReads(ordersReadsBefore, scenario.StaffTarget.OrderId)
                .ShouldBeEmpty("A roleless ingress request read the Orders store: " + call.Path);
            stack.LicensingStoreReads
                .CorrelatedReads(licensingReadsBefore, scenario.StaffTarget.OrderId)
                .ShouldBeEmpty("A roleless ingress request read the Licensing store: " + call.Path);
            (after.TokenExchange - before.TokenExchange).ShouldBe(0, "A denied ingress request performed a token exchange: " + call.Path);
            (observed.ServerCount(stack.OrdersHttpAddress.Port, call.Path) - ordersServerBefore).ShouldBe(0, "A denied ingress request reached the Orders HTTP listener: " + call.Path);
            (after.Directory - before.Directory).ShouldBe(0, "A denied ingress request resolved a tenant directory: " + call.Path);
            (after.GrpcOrders - before.GrpcOrders).ShouldBe(0, "A denied ingress request made an Orders gRPC call: " + call.Path);
            (after.GrpcLicensing - before.GrpcLicensing).ShouldBe(0, "A denied ingress request made a Licensing gRPC call: " + call.Path);
            observed.HasServiceSideDescendant(roots, IsTokenExchange).ShouldBeFalse("The edge exchanged a token before rejecting the missing role: " + call.Path);
            observed.HasServiceSideDescendant(roots, observation => IsHttpTo(observation, stack.OrdersHttpAddress)).ShouldBeFalse("The edge forwarded before rejecting the missing role: " + call.Path);
            observed.HasServiceSideDescendant(roots, observation => IsServer(observation, stack.OrdersHttpAddress.Port, call.Path)).ShouldBeFalse("The Orders listener accepted a forwarded roleless request: " + call.Path);
            await AssertNoSideEffectsAsync(scenario, observed, sideEffects, [call.Handler], cancellationToken).ConfigureAwait(true);
        }
    }

#pragma warning disable MA0051 // The ordered malformed, unknown and valid tenant matrix reads as one proof.
    private static async Task AssertExchangedTokenDeniedBeforeTenantBindingAsync(
        DenialScenario scenario,
        CommerceBoundaryObserver observed,
        CommerceHttp orders,
        string noRoleOrdersToken,
        CancellationToken cancellationToken)
    {
        var stack = scenario.Stack;
        var tenant = scenario.Keycloak.TenantOneId;
        var tenants = new (string Label, string Value)[]
        {
            ("malformed", "not-a-uuid"),
            ("nonexistent", Guid.NewGuid().ToString("D")),
            ("valid", tenant.ToString("D")),
        };

        foreach (var (label, tenantValue) in tenants)
        {
            var prefix = TenantOrdersPath(tenantValue);
            var orderPath = prefix + "/" + scenario.StaffTarget.OrderId.ToString("D");
            var calls = new (HttpMethod Method, string Path, JsonObject? Body, string Handler)[]
            {
                (HttpMethod.Get, prefix, null, ListAdminHandler),
                (HttpMethod.Get, TenantCatalogPath(tenantValue), null, CatalogHandler),
                (HttpMethod.Get, orderPath, null, AdminDetailHandler),
                (HttpMethod.Post, orderPath + "/decision", new JsonObject
                {
                    ["decision"] = "reject",
                    ["reason"] = "same-realm-roleless-denied",
                    ["expectedRevision"] = scenario.StaffTargetRevision,
                }, DecideHandler),
                (HttpMethod.Post, orderPath + "/placement-evidence", new JsonObject
                {
                    ["placementId"] = CommerceTestConfiguration.SharedPlacementId.ToString("D"),
                    ["evidenceReference"] = "same-realm-roleless-denied",
                    ["expectedRevision"] = scenario.StaffTargetRevision,
                }, PlacementHandler),
            };

            foreach (var call in calls)
            {
                // Force the directory path to be observable if authorization were skipped before binding.
                await InvalidateTenantAsync(stack.Orders, tenant, cancellationToken).ConfigureAwait(true);
                var before = observed.Counts(stack);
                var sideEffects = await CaptureSideEffectsAsync(scenario, observed, cancellationToken).ConfigureAwait(true);
                var ordersReadsBefore = stack.OrdersStoreReads.Sequence;
                var started = DateTime.UtcNow;
                var denied = await orders.SendAsync(call.Method, call.Path, noRoleOrdersToken, call.Body, cancellationToken).ConfigureAwait(true);
                AssertForbidden(denied, $"{label} tenant {call.Path}");
                _ = await observed.WaitForServerRootsAsync(stack.OrdersHttpAddress.Port, call.Path, started, cancellationToken).ConfigureAwait(true);
                var after = observed.Counts(stack);

                stack.OrdersStoreReads
                    .CorrelatedReads(ordersReadsBefore, scenario.StaffTarget.OrderId)
                    .ShouldBeEmpty($"{label} tenant read the Orders store: {call.Path}");
                (after.Directory - before.Directory).ShouldBe(0, $"{label} tenant reached the directory: {call.Path}");
                (after.Provider - before.Provider).ShouldBe(0, $"{label} tenant reached the Stripe provider: {call.Path}");
                (after.GrpcOrders - before.GrpcOrders).ShouldBe(0, $"{label} tenant made an Orders gRPC call: {call.Path}");
                (after.GrpcLicensing - before.GrpcLicensing).ShouldBe(0, $"{label} tenant made a Licensing gRPC call: {call.Path}");
                await AssertNoSideEffectsAsync(scenario, observed, sideEffects, [call.Handler], cancellationToken).ConfigureAwait(true);
            }
        }
    }
#pragma warning restore MA0051

#pragma warning disable MA0051 // The three ordered private RPC denials read better as one acceptance proof.
    private static async Task AssertPrivateRpcsDeniedWithoutSideEffectsAsync(
        DenialScenario scenario,
        CommerceBoundaryObserver observed,
        string noRoleOrdersToken,
        CancellationToken cancellationToken)
    {
        var stack = scenario.Stack;
        var tenant = scenario.Keycloak.TenantOneId;

        await InvalidateTenantAsync(stack.Orders, tenant, cancellationToken).ConfigureAwait(true);
        var entitlementSideEffects = await CaptureSideEffectsAsync(scenario, observed, cancellationToken).ConfigureAwait(true);
        var entitlementWindow = observed.Counts(stack);
        var entitlementOrdersReads = stack.OrdersStoreReads.Sequence;
        var entitlementLicensingReads = stack.LicensingStoreReads.Sequence;
        var entitlementStarted = DateTime.UtcNow;
        var entitlementDenied = await Should.ThrowAsync<RpcException>(async () =>
            _ = await CommerceFlow.CheckEntitlementAsync(
                stack,
                noRoleOrdersToken,
                tenant,
                scenario.LicenseOrder.OrderId,
                scenario.LicenseOrder.SubscriptionId,
                scenario.DesiredRevision,
                cancellationToken).ConfigureAwait(false)).ConfigureAwait(true);
        entitlementDenied.StatusCode.ShouldBe(StatusCode.Unauthenticated);
        await AssertPrivateDenialAsync(
            scenario,
            observed,
            entitlementSideEffects,
            entitlementWindow,
            entitlementOrdersReads,
            entitlementLicensingReads,
            stack.OrdersAddress.Port,
            OrdersEntitlementPath,
            entitlementStarted,
            triggerTargetsOrders: true,
            EntitlementHandler,
            cancellationToken).ConfigureAwait(true);

        await InvalidateTenantAsync(stack.Licensing, tenant, cancellationToken).ConfigureAwait(true);
        var licenseSideEffects = await CaptureSideEffectsAsync(scenario, observed, cancellationToken).ConfigureAwait(true);
        var licenseWindow = observed.Counts(stack);
        var licenseOrdersReads = stack.OrdersStoreReads.Sequence;
        var licenseLicensingReads = stack.LicensingStoreReads.Sequence;
        var licenseStarted = DateTime.UtcNow;
        var licenseDenied = await Should.ThrowAsync<RpcException>(async () =>
            _ = await CommerceFlow.GetCurrentLicenseWithTokenAsync(
                stack,
                noRoleOrdersToken,
                tenant,
                scenario.LicenseOrder.OrderId,
                scenario.LicenseOrder.SubscriptionId,
                scenario.DesiredRevision,
                cancellationToken).ConfigureAwait(false)).ConfigureAwait(true);
        licenseDenied.StatusCode.ShouldBe(StatusCode.Unauthenticated);
        await AssertPrivateDenialAsync(
            scenario,
            observed,
            licenseSideEffects,
            licenseWindow,
            licenseOrdersReads,
            licenseLicensingReads,
            stack.LicensingAddress.Port,
            LicensingReadPath,
            licenseStarted,
            triggerTargetsOrders: false,
            LicenseReadHandler,
            cancellationToken).ConfigureAwait(true);

        await InvalidateTenantAsync(stack.Licensing, tenant, cancellationToken).ConfigureAwait(true);
        var verifySideEffects = await CaptureSideEffectsAsync(scenario, observed, cancellationToken).ConfigureAwait(true);
        var verifyWindow = observed.Counts(stack);
        var verifyOrdersReads = stack.OrdersStoreReads.Sequence;
        var verifyLicensingReads = stack.LicensingStoreReads.Sequence;
        var verifyStarted = DateTime.UtcNow;
        var verifyDenied = await Should.ThrowAsync<RpcException>(async () =>
            _ = await CommerceFlow.VerifyWithTokenAsync(
                stack,
                noRoleOrdersToken,
                scenario.LicenseDocument,
                tenant,
                scenario.LicenseOrder.SubscriptionId,
                cancellationToken).ConfigureAwait(false)).ConfigureAwait(true);
        verifyDenied.StatusCode.ShouldBe(StatusCode.Unauthenticated);
        await AssertPrivateDenialAsync(
            scenario,
            observed,
            verifySideEffects,
            verifyWindow,
            verifyOrdersReads,
            verifyLicensingReads,
            stack.LicensingAddress.Port,
            LicensingVerifyPath,
            verifyStarted,
            triggerTargetsOrders: false,
            LicenseVerifyHandler,
            cancellationToken).ConfigureAwait(true);
    }
#pragma warning restore MA0051

    private static async Task AssertPrivateDenialAsync(
        DenialScenario scenario,
        CommerceBoundaryObserver observed,
        SideEffectSnapshot sideEffects,
        BoundaryCounts before,
        long ordersReadsBefore,
        long licensingReadsBefore,
        int port,
        string path,
        DateTime started,
        bool triggerTargetsOrders,
        string handler,
        CancellationToken cancellationToken)
    {
        var stack = scenario.Stack;
        _ = await observed.WaitForServerRootsAsync(port, path, started, cancellationToken).ConfigureAwait(true);
        var after = observed.Counts(stack);
        stack.OrdersStoreReads
            .CorrelatedReads(ordersReadsBefore, scenario.LicenseOrder.OrderId)
            .ShouldBeEmpty("A denied private RPC read the Orders store: " + path);
        stack.LicensingStoreReads
            .CorrelatedReads(licensingReadsBefore, scenario.LicenseOrder.OrderId)
            .ShouldBeEmpty("A denied private RPC read the Licensing store: " + path);
        (after.Directory - before.Directory).ShouldBe(0, "A denied private RPC resolved a tenant directory: " + path);
        (after.Provider - before.Provider).ShouldBe(0, "A denied private RPC reached the Stripe provider: " + path);
        var triggerDelta = triggerTargetsOrders ? after.GrpcOrders - before.GrpcOrders : after.GrpcLicensing - before.GrpcLicensing;
        triggerDelta.ShouldBeGreaterThan(0, "The denied private call did not reach its listener: " + path);
        var downCallDelta = triggerTargetsOrders ? after.GrpcLicensing - before.GrpcLicensing : after.GrpcOrders - before.GrpcOrders;
        downCallDelta.ShouldBe(0, "A denied private RPC made a service down-call: " + path);
        await AssertNoSideEffectsAsync(scenario, observed, sideEffects, [handler], cancellationToken).ConfigureAwait(true);
    }

    private static async Task<SideEffectSnapshot> CaptureSideEffectsAsync(
        DenialScenario scenario,
        CommerceBoundaryObserver observed,
        CancellationToken cancellationToken)
    {
        var stack = scenario.Stack;
        var tenant = scenario.Keycloak.TenantOneId;
        return new SideEffectSnapshot(
            (await OrderStateAsync(stack, scenario.LicenseOrder.OrderId, cancellationToken).ConfigureAwait(true)).ShouldNotBeNull(),
            (await OrderStateAsync(stack, scenario.StaffTarget.OrderId, cancellationToken).ConfigureAwait(true)).ShouldNotBeNull(),
            (await LicensingStateAsync(stack, tenant, scenario.LicenseOrder.OrderId, cancellationToken).ConfigureAwait(true)).ShouldNotBeNull(),
            (await LicensingStateAsync(stack, tenant, scenario.StaffTarget.OrderId, cancellationToken).ConfigureAwait(true)).ShouldNotBeNull(),
            await Db.ScalarAsync(stack.Postgres.Orders.ConnectionString, AuditTotalSql, cancellationToken).ConfigureAwait(true),
            await Db.ScalarAsync(stack.Postgres.Orders.ConnectionString, OrderAuditCountSql, cancellationToken, scenario.LicenseOrder.OrderId).ConfigureAwait(true),
            await Db.ScalarAsync(stack.Postgres.Orders.ConnectionString, OrderAuditCountSql, cancellationToken, scenario.StaffTarget.OrderId).ConfigureAwait(true),
            ProviderSnapshotOf(stack, scenario.LicenseOrder.OrderId),
            ProviderSnapshotOf(stack, scenario.StaffTarget.OrderId),
            observed.HandlerCounts(),
            observed.DirectoryRequestCount(),
            observed.ProviderRequestCount(stack.Stripe.BaseUrl),
            observed.TokenExchangeCount());
    }

    private static async Task AssertNoSideEffectsAsync(
        DenialScenario scenario,
        CommerceBoundaryObserver observed,
        SideEffectSnapshot expected,
        IReadOnlyList<string> handlers,
        CancellationToken cancellationToken)
    {
        var stack = scenario.Stack;
        var tenant = scenario.Keycloak.TenantOneId;
        var handlersAfter = observed.HandlerCounts();
        foreach (var handler in handlers)
        {
            handlersAfter.GetValueOrDefault(handler).ShouldBe(expected.HandlerCounts.GetValueOrDefault(handler), handler);
        }

        (await OrderStateAsync(stack, scenario.LicenseOrder.OrderId, cancellationToken).ConfigureAwait(true)).ShouldBe(expected.LicenseOrderState);
        (await OrderStateAsync(stack, scenario.StaffTarget.OrderId, cancellationToken).ConfigureAwait(true)).ShouldBe(expected.StaffTargetOrderState);
        (await LicensingStateAsync(stack, tenant, scenario.LicenseOrder.OrderId, cancellationToken).ConfigureAwait(true)).ShouldBe(expected.LicenseLicensingState);
        (await LicensingStateAsync(stack, tenant, scenario.StaffTarget.OrderId, cancellationToken).ConfigureAwait(true)).ShouldBe(expected.StaffTargetLicensingState);
        (await Db.ScalarAsync(stack.Postgres.Orders.ConnectionString, AuditTotalSql, cancellationToken).ConfigureAwait(true)).ShouldBe(expected.AuditTotal);
        (await Db.ScalarAsync(stack.Postgres.Orders.ConnectionString, OrderAuditCountSql, cancellationToken, scenario.LicenseOrder.OrderId).ConfigureAwait(true)).ShouldBe(expected.LicenseOrderAuditCount);
        (await Db.ScalarAsync(stack.Postgres.Orders.ConnectionString, OrderAuditCountSql, cancellationToken, scenario.StaffTarget.OrderId).ConfigureAwait(true)).ShouldBe(expected.StaffTargetAuditCount);
        ProviderSnapshotOf(stack, scenario.LicenseOrder.OrderId).ShouldBe(expected.LicenseProvider);
        ProviderSnapshotOf(stack, scenario.StaffTarget.OrderId).ShouldBe(expected.StaffTargetProvider);
        observed.DirectoryRequestCount().ShouldBe(expected.DirectoryRequests, "A request resolved the tenant directory.");
        observed.ProviderRequestCount(stack.Stripe.BaseUrl).ShouldBe(expected.ProviderRequests, "A request reached the Stripe provider.");
        observed.TokenExchangeCount().ShouldBe(expected.TokenExchangeRequests, "A request exchanged a token.");
    }

    private static Task AssertNoHandlerOrDurableEffectsAsync(
        DenialScenario scenario,
        CommerceBoundaryObserver observed,
        SideEffectSnapshot initial,
        CancellationToken cancellationToken) =>
        AssertNoSideEffectsAsync(scenario, observed, initial, AllHandlers, cancellationToken);

    private static async Task InvalidateTenantAsync(CommerceHost host, Guid tenantId, CancellationToken cancellationToken)
    {
        var scope = host.Application.Services.CreateAsyncScope();
        try
        {
            var store = scope.ServiceProvider.GetRequiredService<KeycloakTenantStore>();
            await store.InvalidateAsync(tenantId.ToString("D"), cancellationToken).ConfigureAwait(true);
        }
        finally
        {
            await scope.DisposeAsync().ConfigureAwait(true);
        }
    }

    private static string TenantOrdersPath(string tenantValue) =>
        "/v1/admin/commerce/tenants/" + tenantValue + "/orders";

    private static string TenantCatalogPath(string tenantValue) =>
        "/v1/admin/commerce/tenants/" + tenantValue + "/catalog";

    private static void AssertForbidden(ApiResponse response, string because)
    {
        response.Status.ShouldBe(HttpStatusCode.Forbidden, because + " " + response.Body);
        if (response.Body.Length > 0)
        {
            response.Code().ShouldBe(CommerceErrorCodes.Forbidden, because);
        }
    }

    private static void AssertPrimaryStaffToken(string token, CommerceKeycloakFixture keycloak, string subjectId, bool expectStaffRoles)
    {
        var parsed = new JsonWebToken(token);
        parsed.Issuer.ShouldBe(keycloak.Issuer.AbsoluteUri.TrimEnd('/'));
        parsed.Audiences.ShouldContain(CommerceAuth.CommerceAdminGatewayAudience, StringComparer.Ordinal);
        parsed.Azp.ShouldBe(CommerceAuth.AdminWebClientId);
        parsed.Subject.ShouldBe(subjectId);
        AssertResourceRoles(token, CommerceAuth.CommerceAdminGatewayAudience, expectStaffRoles);
    }

    private static void AssertExchangedHttpToken(string token, CommerceKeycloakFixture keycloak, string subjectId, bool expectStaffRoles)
    {
        var parsed = new JsonWebToken(token);
        parsed.Issuer.ShouldBe(keycloak.Issuer.AbsoluteUri.TrimEnd('/'));
        parsed.Audiences.ShouldContain(CommerceAuth.OrdersHttpAudience, StringComparer.Ordinal);
        parsed.Azp.ShouldBe(CommerceAuth.AdminEdgeClientId);
        parsed.Subject.ShouldBe(subjectId);
        AssertResourceRoles(token, CommerceAuth.OrdersHttpAudience, expectStaffRoles);
    }

    private static void AssertDelegatedWatchdogToken(
        string ingressToken,
        string delegatedToken,
        CommerceKeycloakFixture keycloak,
        string subjectId)
    {
        var ingress = new JsonWebToken(ingressToken);
        ingress.Subject.ShouldBe(subjectId);
        ingress.Azp.ShouldBe(CommerceAuth.AdminWebClientId);
        ResourceRoles(ingressToken, CommerceAuth.CommerceAdminGatewayAudience)
            .ToHashSet(StringComparer.Ordinal)
            .SetEquals(StaffRoles)
            .ShouldBeTrue("The ingress JWT must carry the staff ingress roles.");

        var delegated = new JsonWebToken(delegatedToken);
        delegated.Issuer.ShouldBe(keycloak.Issuer.AbsoluteUri.TrimEnd('/'));
        delegated.Audiences.ShouldContain(CommerceAuth.OrdersHttpAudience, StringComparer.Ordinal);
        delegated.Azp.ShouldBe(CommerceAuth.AdminEdgeClientId);
        delegated.Subject.ShouldBe(subjectId);
        ResourceRoles(delegatedToken, CommerceAuth.OrdersHttpAudience)
            .ShouldBeEmpty("The exact delegated JWT sent to Orders must carry no Orders HTTP staff role.");
        var delegatedRealmRoles = RealmRoles(delegatedToken);
        foreach (var role in StaffRoles)
        {
            delegatedRealmRoles.Contains(role, StringComparer.Ordinal).ShouldBeTrue(
                "The exact delegated JWT sent to Orders must retain the ingress realm role " + role + ".");
        }
    }

    private static void AssertResourceRoles(string token, string resource, bool expectStaffRoles)
    {
        var granted = ResourceRoles(token, resource);
        foreach (var role in StaffRoles)
        {
            granted.Contains(role, StringComparer.Ordinal).ShouldBe(expectStaffRoles, role);
        }
    }

    private static void AssertWrongResourceStaffToken(string token, CommerceKeycloakFixture keycloak, string subjectId)
    {
        var parsed = new JsonWebToken(token);
        parsed.Issuer.ShouldBe(keycloak.Issuer.AbsoluteUri.TrimEnd('/'));
        parsed.Audiences.ShouldContain(CommerceAuth.CommerceAdminGatewayAudience, StringComparer.Ordinal);
        parsed.Azp.ShouldBe(CommerceAuth.AdminWebClientId);
        parsed.Subject.ShouldBe(subjectId);
        ResourceRoles(token, CommerceAuth.CommerceAdminGatewayAudience).ShouldBeEmpty("The admin gateway bucket must not inherit the Orders HTTP grants.");
        ResourceRoles(token, CommerceAuth.OrdersHttpAudience).ToHashSet(StringComparer.Ordinal)
            .SetEquals(StaffRoles).ShouldBeTrue("The token must carry the operation roles under the Orders HTTP resource.");
    }

    private static void AssertIngressOnlyStaffToken(string token, CommerceKeycloakFixture keycloak, string subjectId)
    {
        var parsed = new JsonWebToken(token);
        parsed.Issuer.ShouldBe(keycloak.Issuer.AbsoluteUri.TrimEnd('/'));
        parsed.Audiences.ShouldContain(CommerceAuth.CommerceAdminGatewayAudience, StringComparer.Ordinal);
        parsed.Azp.ShouldBe(CommerceAuth.AdminWebClientId);
        parsed.Subject.ShouldBe(subjectId);
        ResourceRoles(token, CommerceAuth.CommerceAdminGatewayAudience).ToHashSet(StringComparer.Ordinal)
            .SetEquals(StaffRoles).ShouldBeTrue("The token must carry all ingress roles under the admin gateway resource.");
        ResourceRoles(token, CommerceAuth.OrdersHttpAudience).ShouldBeEmpty("The token must have no Orders HTTP role.");
    }

    private static void AssertExactResourceRoles(string token, string resource, params string[] expectedRoles)
    {
        var granted = ResourceRoles(token, resource);
        granted.ToHashSet(StringComparer.Ordinal).SetEquals(expectedRoles).ShouldBeTrue(
            "The token resource-role bucket " + resource + " did not contain exactly " + string.Join(", ", expectedRoles) + ".");
    }

    private static string[] RealmRoles(string token)
    {
        var parts = token.Split('.');
        parts.Length.ShouldBe(3);
        var body = parts[1].Replace('-', '+').Replace('_', '/');
        body = body.PadRight(body.Length + ((4 - (body.Length % 4)) % 4), '=');
        using var document = JsonDocument.Parse(Convert.FromBase64String(body));
        return document.RootElement.TryGetProperty("realm_access", out var access)
            && access.ValueKind == JsonValueKind.Object
            && access.TryGetProperty("roles", out var roles)
            && roles.ValueKind == JsonValueKind.Array
            ? [.. roles.EnumerateArray().Where(value => value.ValueKind == JsonValueKind.String).Select(value => value.GetString()).OfType<string>()]
            : [];
    }

    private static string[] ResourceRoles(string token, string resource)
    {
        var parts = token.Split('.');
        parts.Length.ShouldBe(3);
        var body = parts[1].Replace('-', '+').Replace('_', '/');
        body = body.PadRight(body.Length + ((4 - (body.Length % 4)) % 4), '=');
        using var document = JsonDocument.Parse(Convert.FromBase64String(body));
        return document.RootElement.TryGetProperty("resource_access", out var access)
            && access.ValueKind == JsonValueKind.Object
            && access.TryGetProperty(resource, out var client)
            && client.ValueKind == JsonValueKind.Object
            && client.TryGetProperty("roles", out var roles)
            && roles.ValueKind == JsonValueKind.Array
            ? [.. roles.EnumerateArray().Where(value => value.ValueKind == JsonValueKind.String).Select(value => value.GetString()).OfType<string>()]
            : [];
    }

    private static Task<string?> OrderStateAsync(CommerceStack stack, Guid orderId, CancellationToken cancellationToken) =>
        Db.TextAsync(stack.Postgres.Orders.ConnectionString, OrderStateSql, cancellationToken, orderId);

    private static Task<string?> LicensingStateAsync(CommerceStack stack, Guid tenantId, Guid orderId, CancellationToken cancellationToken) =>
        Db.TextAsync(stack.Postgres.Licensing.ConnectionString, LicensingStateSql, cancellationToken, orderId, tenantId.ToString("D"));

    private static ProviderSnapshot ProviderSnapshotOf(CommerceStack stack, Guid orderId) =>
        new(
            stack.Stripe.State(orderId),
            stack.Stripe.CreateCount(orderId),
            stack.Stripe.SessionCreateAttemptCount(orderId),
            stack.Stripe.PaymentIntentReadCount(orderId));

    private static bool IsTokenExchange(CommerceBoundaryObserver.Observation observation) =>
        string.Equals(observation.Source, "Teck.Cloud.OAuth", StringComparison.Ordinal)
        && string.Equals(observation.Operation, "oauth.token_exchange", StringComparison.Ordinal);

    private static bool IsHttpTo(CommerceBoundaryObserver.Observation observation, Uri origin) =>
        string.Equals(observation.Source, "System.Net.Http", StringComparison.Ordinal)
        && TryUri(observation.Url, out var uri)
        && uri.Port == origin.Port
        && string.Equals(uri.Host, origin.Host, StringComparison.OrdinalIgnoreCase);

    private static bool IsServer(CommerceBoundaryObserver.Observation observation, int port, string path) =>
        (string.Equals(observation.Source, "Microsoft.AspNetCore", StringComparison.Ordinal)
            || string.Equals(observation.Source, "Grpc.AspNetCore.Server", StringComparison.Ordinal))
        && observation.ListenerPort == port
        && (string.Equals(observation.HttpPath, path, StringComparison.Ordinal)
            || observation.Operation.Contains(path, StringComparison.Ordinal));

    private static bool TryUri(string? value, out Uri uri)
    {
        if (Uri.TryCreate(value, UriKind.Absolute, out var parsed))
        {
            uri = parsed;
            return true;
        }

        uri = null!;
        return false;
    }
#pragma warning restore SA1202, SA1204

    private sealed record OperationCall(HttpMethod Method, string Path, JsonObject? Body, string Handler);

    private sealed record DenialScenario(
        CommerceKeycloakFixture Keycloak,
        CommerceStack Stack,
        CommerceHttp Admin,
        Checkout LicenseOrder,
        string LicenseDocument,
        uint DesiredRevision,
        Checkout StaffTarget,
        uint StaffTargetRevision);

    private sealed record SideEffectSnapshot(
        string LicenseOrderState,
        string StaffTargetOrderState,
        string LicenseLicensingState,
        string StaffTargetLicensingState,
        long AuditTotal,
        long LicenseOrderAuditCount,
        long StaffTargetAuditCount,
        ProviderSnapshot LicenseProvider,
        ProviderSnapshot StaffTargetProvider,
        IReadOnlyDictionary<string, int> HandlerCounts,
        int DirectoryRequests,
        int ProviderRequests,
        int TokenExchangeRequests);

    private sealed record ProviderSnapshot(
        ProviderState State,
        int CreateCount,
        int SessionCreateAttemptCount,
        int PaymentIntentReadCount);

    private sealed record BoundaryCounts(
        int Directory,
        int Provider,
        int TokenExchange,
        int GrpcOrders,
        int GrpcLicensing);

    private sealed class CommerceBoundaryObserver : IDisposable
    {
        private readonly ConcurrentQueue<Observation> _observations = new();
        private readonly ActivityListener _listener;

        internal CommerceBoundaryObserver()
        {
            _listener = new ActivityListener
            {
                ShouldListenTo = source => string.Equals(source.Name, "Wolverine", StringComparison.Ordinal)
                    || string.Equals(source.Name, "Microsoft.AspNetCore", StringComparison.Ordinal)
                    || string.Equals(source.Name, "Grpc.AspNetCore.Server", StringComparison.Ordinal)
                    || string.Equals(source.Name, "Teck.Cloud.OAuth", StringComparison.Ordinal)
                    || string.Equals(source.Name, "System.Net.Http", StringComparison.Ordinal)
                    || string.Equals(source.Name, "Grpc.Net.Client", StringComparison.Ordinal),
                Sample = AlwaysSample,
                SampleUsingParentId = AlwaysSampleParent,
                ActivityStopped = activity => _observations.Enqueue(new Observation(
                    activity.TraceId,
                    activity.SpanId,
                    activity.ParentSpanId,
                    activity.Source?.Name ?? string.Empty,
                    activity.OperationName,
                    activity.GetTagItem("message.handler") as string,
                    ServerPort(activity),
                    ServerPath(activity),
                    activity.GetTagItem("url.full") as string,
                    activity.StartTimeUtc)),
            };
            ActivitySource.AddActivityListener(_listener);
        }

        public void Dispose() => _listener.Dispose();

        internal int DirectoryRequestCount() =>
            _observations.Count(observation => IsHttpObservation(observation, pathPrefix: "/admin/realms/"));

        internal int ProviderRequestCount(Uri origin) =>
            _observations.Count(observation => IsHttpToOrigin(observation, origin));

        internal int TokenExchangeCount() => _observations.Count(IsTokenExchange);

        internal int OrdersServiceCallCount(CommerceStack stack) =>
            ServerCount(stack.OrdersAddress.Port, OrdersEntitlementPath) + ClientCallCount(stack.OrdersAddress.Port);

        internal int LicensingServiceCallCount(CommerceStack stack) =>
            ServerCount(stack.LicensingAddress.Port, LicensingReadPath)
            + ServerCount(stack.LicensingAddress.Port, LicensingVerifyPath)
            + ClientCallCount(stack.LicensingAddress.Port);

        internal int HandlerCount(string handler) => _observations.Count(observation =>
            string.Equals(observation.Handler, handler, StringComparison.Ordinal));

        internal Dictionary<string, int> HandlerCounts() =>
            _observations
                .Where(observation => observation.Handler is not null)
                .GroupBy(observation => observation.Handler!, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);

        internal int ServerCount(int port, string path) =>
            _observations.Count(observation => MatchesServerObservation(observation, port, path));

        internal BoundaryCounts Counts(CommerceStack stack) =>
            new(
                DirectoryRequestCount(),
                ProviderRequestCount(stack.Stripe.BaseUrl),
                TokenExchangeCount(),
                OrdersServiceCallCount(stack),
                LicensingServiceCallCount(stack));

        internal async Task<IReadOnlyList<Observation>> WaitForServerRootsAsync(
            int port,
            string path,
            DateTime startedAfterUtc,
            CancellationToken cancellationToken)
        {
            IReadOnlyList<Observation> matches = [];
            await BoundedWait.UntilAsync(
                _ =>
                {
                    var found = _observations
                        .Where(observation => observation.StartedUtc >= startedAfterUtc
                            && MatchesServerObservation(observation, port, path))
                        .ToArray();
                    if (found.Length == 0)
                    {
                        return Task.FromResult(false);
                    }

                    matches = found;
                    return Task.FromResult(true);
                },
                TimeSpan.FromSeconds(10),
                "The request did not reach the expected service listener.",
                cancellationToken).ConfigureAwait(false);
            return matches;
        }

        internal bool HasServiceSideDescendant(IReadOnlyList<Observation> roots, Func<Observation, bool> predicate)
        {
            if (roots.Count == 0)
            {
                return false;
            }

            var traceId = roots[0].TraceId;
            if (roots.Any(root => root.TraceId != traceId))
            {
                return false;
            }

            var spans = _observations.Where(observation => observation.TraceId == traceId).ToArray();
            var covered = new HashSet<ActivitySpanId>(roots.Select(root => root.SpanId));
            bool changed;
            do
            {
                changed = false;
                foreach (var span in spans)
                {
                    if (!span.ParentSpanId.Equals(default)
                        && covered.Contains(span.ParentSpanId)
                        && covered.Add(span.SpanId))
                    {
                        changed = true;
                    }
                }
            }
            while (changed);

            return spans.Any(span => covered.Contains(span.SpanId)
                && !roots.Any(root => root.SpanId == span.SpanId)
                && predicate(span));
        }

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

        private static bool MatchesServerObservation(Observation observation, int port, string path) =>
            (string.Equals(observation.Source, "Microsoft.AspNetCore", StringComparison.Ordinal)
                || string.Equals(observation.Source, "Grpc.AspNetCore.Server", StringComparison.Ordinal))
            && observation.ListenerPort == port
            && (string.Equals(observation.HttpPath, path, StringComparison.Ordinal)
                || observation.Operation.Contains(path, StringComparison.Ordinal));

        private static bool IsHttpObservation(Observation observation, string? pathPrefix = null, string? pathSuffix = null) =>
            string.Equals(observation.Source, "System.Net.Http", StringComparison.Ordinal)
            && TryUri(observation.Url, out var uri)
            && (pathPrefix is null || uri.AbsolutePath.StartsWith(pathPrefix, StringComparison.Ordinal))
            && (pathSuffix is null || uri.AbsolutePath.EndsWith(pathSuffix, StringComparison.Ordinal));

        private static bool IsHttpToOrigin(Observation observation, Uri origin) =>
            string.Equals(observation.Source, "System.Net.Http", StringComparison.Ordinal)
            && TryUri(observation.Url, out var uri)
            && uri.Port == origin.Port
            && string.Equals(uri.Host, origin.Host, StringComparison.OrdinalIgnoreCase);

        private static bool IsGrpcClientObservation(Observation observation) =>
            string.Equals(observation.Source, "Grpc.Net.Client", StringComparison.Ordinal);

        private static int? DestinationPort(Observation observation) =>
            observation.ListenerPort
            ?? (TryUri(observation.Url, out var uri) ? uri.Port : null);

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

        private int ClientCallCount(int port) =>
            _observations.Count(observation =>
                (IsGrpcClientObservation(observation) || IsHttpObservation(observation))
                && DestinationPort(observation) == port);

        internal sealed record Observation(
            ActivityTraceId TraceId,
            ActivitySpanId SpanId,
            ActivitySpanId ParentSpanId,
            string Source,
            string Operation,
            string? Handler,
            int? ListenerPort,
            string? HttpPath,
            string? Url,
            DateTime StartedUtc);
    }

    private sealed class FailingTenantDirectory : ITenantDirectory
    {
        private volatile FailureMode mode = FailureMode.WrappedCache;

        private enum FailureMode
        {
            WrappedCache = 0,
            DirectoryUnavailable = 1,
            Io = 2,
            WrappedIo = 3,
            Connection = 4,
            ClientTimeout = 5,
            UpstreamUnavailable = 6,
            WrappedDatabase = 7,
            Cancellation = 8,
            Inactive = 9,
            Unauthorized = 10,
            WrappedCancellation = 11,
            UnrelatedCancellation = 12,
        }

        public void UseWrappedCache() => mode = FailureMode.WrappedCache;

        public void UseDirectoryUnavailable() => mode = FailureMode.DirectoryUnavailable;

        public void UseIoFailure() => mode = FailureMode.Io;

        public void UseWrappedIoFailure() => mode = FailureMode.WrappedIo;

        public void UseConnectionFailure() => mode = FailureMode.Connection;

        public void UseClientTimeout() => mode = FailureMode.ClientTimeout;

        public void UseUpstreamUnavailable() => mode = FailureMode.UpstreamUnavailable;

        public void UseWrappedDatabaseFailure() => mode = FailureMode.WrappedDatabase;

        public void UseCancellation() => mode = FailureMode.Cancellation;

        public void UseInactive() => mode = FailureMode.Inactive;

        public void UseUnauthorized() => mode = FailureMode.Unauthorized;

        public void UseWrappedCancellation() => mode = FailureMode.WrappedCancellation;

        public void UseUnrelatedCancellation() => mode = FailureMode.UnrelatedCancellation;

        public Task<bool> IsActiveAsync(string tenantId, CancellationToken cancellationToken)
        {
            return mode switch
            {
                FailureMode.DirectoryUnavailable => throw new TenantDirectoryUnavailableException(
                    "fixture-directory-unavailable",
                    new InvalidOperationException("fixture-inner-failure")),
                FailureMode.Io => throw new IOException("fixture-io-failure"),
                FailureMode.WrappedIo => throw new InvalidOperationException(
                    "fixture-directory-failure",
                    new IOException("fixture-wrapped-io-failure")),
                FailureMode.Connection => throw new HttpRequestException("fixture-keycloak-connection"),
                FailureMode.ClientTimeout => throw new TaskCanceledException(
                    "fixture-keycloak-timeout",
                    new TimeoutException("fixture-inner-failure")),
                FailureMode.UpstreamUnavailable => throw new ApiException("fixture-keycloak-upstream")
                {
                    ResponseStatusCode = (int)HttpStatusCode.ServiceUnavailable,
                },
                FailureMode.WrappedDatabase => throw new InvalidOperationException(
                    "fixture-directory-failure",
                    new NpgsqlException("fixture-wrapped-db-failure")),
                FailureMode.Cancellation => Task.FromCanceled<bool>(cancellationToken),
                FailureMode.Inactive => Task.FromResult(false),
                FailureMode.WrappedCancellation => throw new InvalidOperationException(
                    "fixture-wrapped-cancellation",
                    new OperationCanceledException("fixture-caller-cancellation", cancellationToken)),
                FailureMode.UnrelatedCancellation => throw new OperationCanceledException("fixture-unrelated-cancellation"),
                FailureMode.Unauthorized => throw new ApiException("fixture-keycloak-unauthorized")
                {
                    ResponseStatusCode = (int)HttpStatusCode.Unauthorized,
                },
                FailureMode.WrappedCache => throw new InvalidOperationException(
                    "fixture-directory-failure",
                    new ZiggyCreatures.Caching.Fusion.FusionCacheDistributedCacheException(
                        "fixture-cache-failure",
                        new StackExchange.Redis.RedisConnectionException(
                            StackExchange.Redis.ConnectionFailureType.UnableToConnect,
                            StackExchange.Redis.CommandFlags.None,
                            "fixture-redis-failure",
                            new InvalidOperationException("fixture-inner-failure"),
                            default))),
                _ => throw new InvalidOperationException("Unsupported fixture directory mode."),
            };
        }
    }
}
