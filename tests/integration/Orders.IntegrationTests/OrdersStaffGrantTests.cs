using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using SharedKernel.Infrastructure.Http;
using Shouldly;
using Teck.Cloud.Commerce.Contracts;
using Teck.Cloud.Commerce.Orders.Host.Http.Common;
using Xunit;

#pragma warning disable CA1707 // These names distinguish the Orders-owned witnesses in the extraction inventory.
#pragma warning disable MA0051 // Authorization and failure matrices read as one ordered witness sequence.

namespace Orders.IntegrationTests;

/// <summary>Proves staff grant storage, operator auditing, role/UMA ordering and fail-closed enforcement.</summary>
/// <param name="keycloak">The shared disposable identity provider.</param>
/// <param name="databases">Suite servers with private per-test databases, cache and queues.</param>
public sealed class OrdersStaffGrantTests(CommerceKeycloakFixture keycloak, OrdersDatabaseFixture databases) : IClassFixture<OrdersDatabaseFixture>
{
    private const string StaffGrantsMigration = "20261231175636_AddOrdersStaffTenantGrants";

    /// <summary>The live staff endpoint inventory requires server-owned grant metadata, including the catalog route.</summary>
    /// <returns>The metadata inventory assertion task.</returns>
    [Fact]
    public async Task EveryStaffEndpointCarriesGrantRequirementInventory()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var harness = await OrdersHarness.StartAsync(keycloak, ct, databases, backgroundWorkers: false).ConfigureAwait(true);
        var endpoints = harness.Orders.Application.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>()
            .Select(endpoint => new
            {
                Pattern = endpoint.RoutePattern.RawText ?? string.Empty,
                Requirement = endpoint.Metadata.GetMetadata<StaffGrantRequirement>(),
                Public = endpoint.Metadata.GetMetadata<PublicOperationMetadata>(),
            })
            .Where(static endpoint => endpoint.Requirement is not null)
            .ToArray();
        endpoints.Length.ShouldBe(9);
        endpoints.ShouldAllBe(static endpoint => endpoint.Public != null);

        StaffGrantRequirement Requirement(string suffix)
        {
            return endpoints.Single(endpoint => endpoint.Pattern.EndsWith(suffix, StringComparison.Ordinal)).Requirement!;
        }

        _ = Requirement("/admin/commerce/tenants/{tenantId}/orders");
        _ = Requirement("/admin/commerce/tenants/{tenantId}/orders/{orderId:guid}");
        _ = Requirement("/admin/commerce/tenants/{tenantId}/orders/{orderId:guid}/decision");
        _ = Requirement("/admin/commerce/tenants/{tenantId}/orders/{orderId:guid}/placement-evidence");
        _ = Requirement("/admin/commerce/tenants/{tenantId}/catalog");
        _ = Requirement("/admin/commerce/tenants/{tenantId}/workspace");
        _ = Requirement("/admin/commerce/organizations");
        _ = Requirement("/admin/commerce/order-lookup/{orderId}");
        _ = Requirement("/admin/commerce/order-work-queue");

        var catalog = Requirement("/admin/commerce/tenants/{tenantId}/catalog");
        catalog.Permission.ShouldBe(CommerceAuth.OrdersReadPermission);
        catalog.RouteTenantParameter.ShouldBe("tenantId");
        var workspace = Requirement("/admin/commerce/tenants/{tenantId}/workspace");
        workspace.Permission.ShouldBe(CommerceAuth.OrdersReadPermission);
        workspace.RouteTenantParameter.ShouldBe("tenantId");
        Requirement("/admin/commerce/tenants/{tenantId}/orders").Permission.ShouldBe(CommerceAuth.OrdersReadPermission);
        Requirement("/admin/commerce/tenants/{tenantId}/orders/{orderId:guid}").Permission.ShouldBe(CommerceAuth.OrdersReadPermission);
        Requirement("/admin/commerce/tenants/{tenantId}/orders/{orderId:guid}/decision").Permission.ShouldBe(CommerceAuth.OrdersDecidePermission);
        Requirement("/admin/commerce/tenants/{tenantId}/orders/{orderId:guid}/placement-evidence").Permission.ShouldBe(CommerceAuth.PlacementRecordPermission);
        foreach (var discovery in new[] { "/admin/commerce/organizations", "/admin/commerce/order-lookup/{orderId}", "/admin/commerce/order-work-queue" })
        {
            var requirement = Requirement(discovery);
            requirement.Permission.ShouldBe(CommerceAuth.OrdersReadPermission);
            requirement.RouteTenantParameter.ShouldBeNull();
            requirement.Operation.ShouldNotBeNullOrWhiteSpace();
        }
    }

    /// <summary>Grant and revoke procedures audit every call, enforce the 32-organization cap atomically and reject invalid input.</summary>
    /// <returns>The audit and cap assertion task.</returns>
    [Fact]
    public async Task GrantAndRevokeProceduresAuditEnforceCapAndValidateInput()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var harness = await OrdersHarness.StartAsync(keycloak, ct, databases, backgroundWorkers: false).ConfigureAwait(true);
        var connection = harness.Postgres.Orders.ConnectionString;
        var issuer = CommerceStaffGrants.Issuer(keycloak);
        var tenantOne = keycloak.TenantOneId.ToString("D");
        var tenantTwo = keycloak.TenantTwoId.ToString("D");
        await CommerceStaffGrants.AssertGrantsAsync(
            connection,
            issuer,
            keycloak.StaffFull.SubjectId,
            [
                (tenantOne, CommerceAuth.OrdersReadPermission),
                (tenantOne, CommerceAuth.OrdersDecidePermission),
                (tenantOne, CommerceAuth.PlacementRecordPermission),
                (tenantTwo, CommerceAuth.OrdersReadPermission),
                (tenantTwo, CommerceAuth.OrdersDecidePermission),
                (tenantTwo, CommerceAuth.PlacementRecordPermission),
            ],
            ct).ConfigureAwait(true);
        await CommerceStaffGrants.AssertGrantsAsync(
            connection,
            issuer,
            keycloak.StaffReadOnly.SubjectId,
            [(tenantOne, CommerceAuth.OrdersReadPermission), (tenantTwo, CommerceAuth.OrdersReadPermission)],
            ct).ConfigureAwait(true);
        await CommerceStaffGrants.AssertGrantsAsync(connection, issuer, keycloak.StaffNoRoles.SubjectId, [], ct).ConfigureAwait(true);
        var audit = await AuditCountAsync(harness, ct).ConfigureAwait(true);
        audit.ShouldBe(12);

        (await CommerceStaffGrants.GrantAsync(connection, issuer, keycloak.StaffFull.SubjectId, keycloak.TenantOneId, CommerceAuth.OrdersReadPermission, ct).ConfigureAwait(true)).ShouldBeFalse();
        (await AuditCountAsync(harness, ct).ConfigureAwait(true)).ShouldBe(audit + 1);
        await AssertLatestAuditAsync(harness, issuer, keycloak.StaffFull.SubjectId, tenantOne, CommerceAuth.OrdersReadPermission, "grant", changed: false, CommerceStaffGrants.FixtureActor, CommerceStaffGrants.FixtureReason, ct).ConfigureAwait(true);

        audit++;
        (await CommerceStaffGrants.GrantAsync(
            connection,
            issuer,
            keycloak.StaffNoRoles.SubjectId,
            keycloak.TenantOneId,
            CommerceAuth.OrdersReadPermission,
            ct,
            actor: "operator-a",
            reason: "approval-7").ConfigureAwait(true)).ShouldBeTrue();
        (await AuditCountAsync(harness, ct).ConfigureAwait(true)).ShouldBe(audit + 1);
        await AssertLatestAuditAsync(harness, issuer, keycloak.StaffNoRoles.SubjectId, tenantOne, CommerceAuth.OrdersReadPermission, "grant", changed: true, "operator-a", "approval-7", ct).ConfigureAwait(true);

        audit++;
        (await CommerceStaffGrants.RevokeAsync(
            connection,
            issuer,
            keycloak.StaffNoRoles.SubjectId,
            keycloak.TenantOneId,
            CommerceAuth.OrdersReadPermission,
            ct,
            actor: "operator-b",
            reason: "approval-8").ConfigureAwait(true)).ShouldBeTrue();
        (await AuditCountAsync(harness, ct).ConfigureAwait(true)).ShouldBe(audit + 1);
        await AssertLatestAuditAsync(harness, issuer, keycloak.StaffNoRoles.SubjectId, tenantOne, CommerceAuth.OrdersReadPermission, "revoke", changed: true, "operator-b", "approval-8", ct).ConfigureAwait(true);

        audit++;
        (await CommerceStaffGrants.RevokeAsync(connection, issuer, keycloak.StaffNoRoles.SubjectId, keycloak.TenantOneId, CommerceAuth.OrdersReadPermission, ct).ConfigureAwait(true)).ShouldBeFalse();
        (await AuditCountAsync(harness, ct).ConfigureAwait(true)).ShouldBe(audit + 1);
        await AssertLatestAuditAsync(harness, issuer, keycloak.StaffNoRoles.SubjectId, tenantOne, CommerceAuth.OrdersReadPermission, "revoke", changed: false, CommerceStaffGrants.FixtureActor, CommerceStaffGrants.FixtureReason, ct).ConfigureAwait(true);

        audit++;
        _ = await CommerceStaffGrants.GrantAsync(connection, issuer, keycloak.StaffNoRoles.SubjectId, keycloak.TenantOneId, CommerceAuth.OrdersReadPermission, ct).ConfigureAwait(true);
        _ = await CommerceStaffGrants.GrantAsync(connection, issuer, keycloak.StaffNoRoles.SubjectId, keycloak.TenantTwoId, CommerceAuth.OrdersReadPermission, ct).ConfigureAwait(true);
        (await CommerceStaffGrants.RevokeSubjectAsync(connection, issuer, keycloak.StaffNoRoles.SubjectId, ct).ConfigureAwait(true)).ShouldBe(2);
        (await CommerceStaffGrants.ListAsync(connection, issuer, keycloak.StaffNoRoles.SubjectId, ct).ConfigureAwait(true)).ShouldBeEmpty();
        (await AuditCountAsync(harness, ct).ConfigureAwait(true)).ShouldBe(audit + 4);

        const string capSubject = "staff-cap-subject";
        var tenants = Enumerable.Range(0, 31).Select(_ => Guid.NewGuid()).ToArray();
        foreach (var tenant in tenants)
        {
            (await CommerceStaffGrants.GrantAsync(connection, issuer, capSubject, tenant, CommerceAuth.OrdersReadPermission, ct).ConfigureAwait(true)).ShouldBeTrue();
        }

        var contenders = new[] { Guid.NewGuid(), Guid.NewGuid() };
        var outcomes = await Task.WhenAll(contenders.Select(async tenant =>
        {
            try
            {
                return await CommerceStaffGrants.GrantAsync(connection, issuer, capSubject, tenant, CommerceAuth.OrdersReadPermission, ct).ConfigureAwait(true);
            }
            catch (PostgresException exception)
            {
                exception.SqlState.ShouldBe(PostgresErrorCodes.CheckViolation);
                return false;
            }
        })).ConfigureAwait(true);
        outcomes.Count(static outcome => outcome).ShouldBe(1);
        (await Db.ScalarAsync(connection, """SELECT count(DISTINCT "TenantId") FROM orders_authorization."StaffGrants" WHERE "Issuer" = $1 AND "Subject" = $2""", ct, issuer, capSubject).ConfigureAwait(true)).ShouldBe(32);
        (await CommerceStaffGrants.GrantAsync(connection, issuer, capSubject, tenants[0], CommerceAuth.OrdersDecidePermission, ct).ConfigureAwait(true)).ShouldBeTrue();
        var rejected = await Should.ThrowAsync<PostgresException>(() => CommerceStaffGrants.GrantAsync(connection, issuer, capSubject, Guid.NewGuid(), CommerceAuth.OrdersReadPermission, ct)).ConfigureAwait(true);
        rejected.SqlState.ShouldBe(PostgresErrorCodes.CheckViolation);

        audit = await AuditCountAsync(harness, ct).ConfigureAwait(true);
        var invalid = await Should.ThrowAsync<PostgresException>(() => CommerceStaffGrants.GrantAsync(connection, issuer, "invalid-input-subject", keycloak.TenantOneId, CommerceAuth.OrdersReadPermission, ct, actor: " ", reason: "approval")).ConfigureAwait(true);
        invalid.SqlState.ShouldBe("22023");
        var invalidReason = await Should.ThrowAsync<PostgresException>(() => CommerceStaffGrants.GrantAsync(connection, issuer, "invalid-input-subject", keycloak.TenantOneId, CommerceAuth.OrdersReadPermission, ct, reason: " ")).ConfigureAwait(true);
        invalidReason.SqlState.ShouldBe("22023");
        var invalidTenant = await Should.ThrowAsync<PostgresException>(() => Db.ExecuteAsync(
            connection,
            "SELECT orders_authorization.grant_staff_permission($1, $2, $3, $4, $5, $6)",
            ct,
            CommerceStaffGrants.FixtureActor,
            CommerceStaffGrants.FixtureReason,
            issuer,
            "invalid-input-subject",
            "not-a-uuid",
            CommerceAuth.OrdersReadPermission)).ConfigureAwait(true);
        invalidTenant.SqlState.ShouldBe("22023");
        var invalidPermission = await Should.ThrowAsync<PostgresException>(() => CommerceStaffGrants.GrantAsync(connection, issuer, "invalid-input-subject", keycloak.TenantOneId, "CommerceOrdersWrite", ct)).ConfigureAwait(true);
        invalidPermission.SqlState.ShouldBe("22023");
        (await AuditCountAsync(harness, ct).ConfigureAwait(true)).ShouldBe(audit);
    }

    /// <summary>Legacy staff routes enforce role or UMA before grant SQL, missing or mismatched grants before protected work, and audit allowed actions.</summary>
    /// <returns>The ordered authorization witness task.</returns>
    [Fact]
    public async Task LegacyStaffRoutesEnforceRoleUmaGrantAndAuthenticatedAuditWithOrderedWitnesses()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var harness = await OrdersHarness.StartAsync(keycloak, ct, databases, backgroundWorkers: false).ConfigureAwait(true);
        using var http = harness.Http();
        var checkout = await CreatePaidOrderAsync(keycloak, harness, http, ct).ConfigureAwait(true);
        var tenant = keycloak.TenantOneId;
        var detail = OrdersFlow.AdminPath(tenant, checkout.OrderId);
        var list = detail[..detail.LastIndexOf('/', StringComparison.Ordinal)];
        var decisionPath = detail + "/decision";
        var evidencePath = detail + "/placement-evidence";
        var catalogPath = "/v1/admin/commerce/tenants/" + tenant.ToString("D") + "/catalog";
        var connection = harness.Postgres.Orders.ConnectionString;
        var issuer = CommerceStaffGrants.Issuer(keycloak);
        var snapshot = await SnapshotAsync(harness, checkout.OrderId, ct).ConfigureAwait(true);
        var calls = harness.Licenses.Calls(checkout.OrderId).Count;

        var noRoles = await harness.AdminTokenAsync(keycloak.StaffNoRoles, ct).ConfigureAwait(true);
        var ingressOnly = await harness.AdminTokenAsync(keycloak.StaffIngressOnly, ct).ConfigureAwait(true);
        var decisionBody = new JsonObject { ["decision"] = "approve", ["reason"] = "grant-matrix-approval", ["expectedRevision"] = 1u };
        var evidenceBody = new JsonObject { ["placementId"] = CommerceTestConfiguration.SharedPlacementId.ToString("D"), ["evidenceReference"] = "grant-matrix-evidence", ["expectedRevision"] = 1u };
        foreach (var deniedToken in new[] { noRoles, ingressOnly })
        {
            foreach (var (path, body) in new (string, JsonObject?)[]
            {
                (list, null),
                (detail, null),
                (decisionPath, decisionBody),
                (evidencePath, evidenceBody),
                (catalogPath, null),
            })
            {
                var (denied, work) = await harness.Store.ObserveHttpAsync(http, deniedToken, path, body, ct).ConfigureAwait(true);
                denied.Status.ShouldBe(HttpStatusCode.Forbidden, denied.Body);
                if (denied.Body.Length > 0)
                {
                    denied.Code().ShouldBe(CommerceErrorCodes.Forbidden);
                }

                denied.Body.ShouldNotContain(checkout.OrderId.ToString("D"));
                work.Grants.ShouldBeEmpty();
                work.DirectoryCalls.ShouldBe(0);
                work.Commands.ShouldBeEmpty();
            }
        }

        (await SnapshotAsync(harness, checkout.OrderId, ct).ConfigureAwait(true)).ShouldBe(snapshot);
        harness.Licenses.Calls(checkout.OrderId).Count.ShouldBe(calls);

        var readOnly = await harness.AdminTokenAsync(keycloak.StaffReadOnly, ct).ConfigureAwait(true);
        _ = await CommerceStaffGrants.RevokeAsync(connection, issuer, keycloak.StaffReadOnly.SubjectId, tenant, CommerceAuth.OrdersReadPermission, ct).ConfigureAwait(true);
        var (missing, missingWork) = await harness.Store.ObserveHttpAsync(http, readOnly, detail, body: null, ct).ConfigureAwait(true);
        missing.Status.ShouldBe(HttpStatusCode.Forbidden, missing.Body);
        missing.Code().ShouldBe(CommerceErrorCodes.Forbidden);
        _ = missingWork.Grants.ShouldHaveSingleItem();
        missingWork.Grants.Single().Permission.ShouldBe(CommerceAuth.OrdersReadPermission);
        missingWork.Grants.Single().TenantCount.ShouldBe(1);
        missingWork.DirectoryCalls.ShouldBe(0);
        missingWork.Commands.ShouldBeEmpty();
        var (missingCatalog, missingCatalogWork) = await harness.Store.ObserveHttpAsync(http, readOnly, catalogPath, body: null, ct).ConfigureAwait(true);
        missingCatalog.Status.ShouldBe(HttpStatusCode.Forbidden, missingCatalog.Body);
        missingCatalog.Code().ShouldBe(CommerceErrorCodes.Forbidden);
        _ = missingCatalogWork.Grants.ShouldHaveSingleItem();
        missingCatalogWork.Grants.Single().Permission.ShouldBe(CommerceAuth.OrdersReadPermission);
        missingCatalogWork.Grants.Single().TenantCount.ShouldBe(1);
        missingCatalogWork.DirectoryCalls.ShouldBe(0);
        missingCatalogWork.Commands.ShouldBeEmpty();
        (await SnapshotAsync(harness, checkout.OrderId, ct).ConfigureAwait(true)).ShouldBe(snapshot);

        _ = await CommerceStaffGrants.RevokeAsync(connection, issuer, keycloak.StaffReadOnly.SubjectId, keycloak.TenantTwoId, CommerceAuth.OrdersReadPermission, ct).ConfigureAwait(true);
        _ = await CommerceStaffGrants.GrantAsync(connection, issuer, keycloak.StaffReadOnly.SubjectId, tenant, CommerceAuth.OrdersDecidePermission, ct).ConfigureAwait(true);
        var (mismatch, mismatchWork) = await harness.Store.ObserveHttpAsync(http, readOnly, detail, body: null, ct).ConfigureAwait(true);
        mismatch.Status.ShouldBe(HttpStatusCode.Forbidden, mismatch.Body);
        mismatchWork.Grants.ShouldHaveSingleItem().TenantCount.ShouldBe(0);
        mismatchWork.DirectoryCalls.ShouldBe(0);
        mismatchWork.Commands.ShouldBeEmpty();
        var (mismatchCatalog, mismatchCatalogWork) = await harness.Store.ObserveHttpAsync(http, readOnly, catalogPath, body: null, ct).ConfigureAwait(true);
        mismatchCatalog.Status.ShouldBe(HttpStatusCode.Forbidden, mismatchCatalog.Body);
        mismatchCatalog.Code().ShouldBe(CommerceErrorCodes.Forbidden);
        mismatchCatalogWork.Grants.ShouldHaveSingleItem().TenantCount.ShouldBe(0);
        mismatchCatalogWork.DirectoryCalls.ShouldBe(0);
        mismatchCatalogWork.Commands.ShouldBeEmpty();
        var (roleDenied, roleWork) = await harness.Store.ObserveHttpAsync(http, readOnly, decisionPath, decisionBody, ct).ConfigureAwait(true);
        roleDenied.Status.ShouldBe(HttpStatusCode.Forbidden, roleDenied.Body);
        roleWork.Grants.ShouldBeEmpty();
        roleWork.DirectoryCalls.ShouldBe(0);
        roleWork.Commands.ShouldBeEmpty();
        (await SnapshotAsync(harness, checkout.OrderId, ct).ConfigureAwait(true)).ShouldBe(snapshot);

        var staff = await harness.AdminTokenAsync(keycloak.StaffFull, ct).ConfigureAwait(true);
        var (catalogResponse, catalogWork) = await harness.Store.ObserveHttpAsync(http, staff, catalogPath, body: null, ct).ConfigureAwait(true);
        catalogResponse.Status.ShouldBe(HttpStatusCode.OK, catalogResponse.Body);
        AssertAllowedWork(catalogWork, issuer, keycloak.StaffFull.SubjectId, CommerceAuth.OrdersReadPermission, honestTenantCount: 2, expectedOrdersWork: false);
        catalogWork.Commands.ShouldBeEmpty();
        var (detailResponse, detailWork) = await harness.Store.ObserveHttpAsync(http, staff, detail, body: null, ct).ConfigureAwait(true);
        detailResponse.Status.ShouldBe(HttpStatusCode.OK, detailResponse.Body);
        AssertAllowedWork(detailWork, issuer, keycloak.StaffFull.SubjectId, CommerceAuth.OrdersReadPermission, honestTenantCount: 2, expectedOrdersWork: true);
        var revision = detailResponse.Json()["revision"]!.GetValue<uint>();
        var approvedBody = new JsonObject { ["decision"] = "approve", ["reason"] = "grant-matrix-approval", ["expectedRevision"] = revision };
        var (approvedResponse, approvedWork) = await harness.Store.ObserveHttpAsync(http, staff, decisionPath, approvedBody, ct).ConfigureAwait(true);
        approvedResponse.Status.ShouldBe(HttpStatusCode.OK, approvedResponse.Body);
        AssertAllowedWork(approvedWork, issuer, keycloak.StaffFull.SubjectId, CommerceAuth.OrdersDecidePermission, honestTenantCount: 2, expectedOrdersWork: true);
        approvedWork.Commands.ShouldContain(command => command.CommandText.Contains("INSERT INTO orders.\"OrderAudit\"", StringComparison.Ordinal));
        var approvedRevision = approvedResponse.Json()["revision"]!.GetValue<uint>();
        await AssertAuditActorAsync(harness, checkout.OrderId, keycloak.StaffFull.SubjectId, "grant-matrix-approval", ct).ConfigureAwait(true);

        var binding = new PlacementBinding(tenant, checkout.OrderId, checkout.SubscriptionId, CommerceTestConfiguration.SharedPlacementId);
        await CommercePostgresFixture.BindPlacementAsync(harness.Postgres.SharedTarget, binding, ct).ConfigureAwait(true);
        var approvedEvidenceBody = new JsonObject
        {
            ["placementId"] = binding.PlacementId.ToString("D"),
            ["evidenceReference"] = "grant-matrix-evidence",
            ["expectedRevision"] = approvedRevision,
        };
        var (evidenceResponse, evidenceWork) = await harness.Store.ObserveHttpAsync(http, staff, evidencePath, approvedEvidenceBody, ct).ConfigureAwait(true);
        evidenceResponse.Status.ShouldBe(HttpStatusCode.OK, evidenceResponse.Body);
        AssertAllowedWork(evidenceWork, issuer, keycloak.StaffFull.SubjectId, CommerceAuth.PlacementRecordPermission, honestTenantCount: 2, expectedOrdersWork: true);
        evidenceWork.Commands.ShouldContain(command => command.CommandText.Contains("INSERT INTO orders.\"OrderAudit\"", StringComparison.Ordinal));
        await AssertAuditActorAsync(harness, checkout.OrderId, keycloak.StaffFull.SubjectId, "grant-matrix-evidence", ct).ConfigureAwait(true);

        var malformedBefore = await SnapshotAsync(harness, checkout.OrderId, ct).ConfigureAwait(true);
        foreach (var malformedPath in new[] { "/v1/admin/commerce/tenants/not-a-uuid/orders", "/v1/admin/commerce/tenants/not-a-uuid/catalog" })
        {
            var (malformed, malformedWork) = await harness.Store.ObserveHttpAsync(http, staff, malformedPath, body: null, ct).ConfigureAwait(true);
            malformed.Status.ShouldBe(HttpStatusCode.BadRequest, malformed.Body);
            malformed.Code().ShouldBe(CommerceErrorCodes.InvalidRequest);
            _ = malformedWork.Grants.ShouldHaveSingleItem();
            malformedWork.DirectoryCalls.ShouldBe(0);
            malformedWork.Commands.ShouldBeEmpty();
        }

        (await SnapshotAsync(harness, checkout.OrderId, ct).ConfigureAwait(true)).ShouldBe(malformedBefore);
        _ = await CommerceStaffGrants.RevokeSubjectAsync(connection, issuer, keycloak.StaffReadOnly.SubjectId, ct).ConfigureAwait(true);
    }

    /// <summary>Confirmed revocations apply to a reused token and unavailable authority or discovery dependencies fail closed without partial data.</summary>
    /// <returns>The revocation and failure-path witness task.</returns>
    [Fact]
    public async Task GrantChangesTakeEffectOnSameTokenAndFailurePathsFailClosed()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var harness = await OrdersHarness.StartAsync(keycloak, ct, databases, backgroundWorkers: false).ConfigureAwait(true);
        using var http = harness.Http();
        var checkout = await CreatePaidOrderAsync(keycloak, harness, http, ct).ConfigureAwait(true);
        var connection = harness.Postgres.Orders.ConnectionString;
        var issuer = CommerceStaffGrants.Issuer(keycloak);
        var tenantOne = keycloak.TenantOneId;
        var detail = OrdersFlow.AdminPath(tenantOne, checkout.OrderId);
        var catalogPath = "/v1/admin/commerce/tenants/" + tenantOne.ToString("D") + "/catalog";

        var staff = await harness.AdminTokenAsync(keycloak.StaffFull, ct).ConfigureAwait(true);
        var snapshot = await SnapshotAsync(harness, checkout.OrderId, ct).ConfigureAwait(true);

        harness.Store.FailGrantReads = true;
        try
        {
            var (detailFailure, detailWork) = await harness.Store.ObserveHttpAsync(http, staff, detail, body: null, ct).ConfigureAwait(true);
            AssertUnavailable(detailFailure, checkout.OrderId.ToString("D"));
            detailWork.Grants.ShouldHaveSingleItem().Failed.ShouldBeTrue();
            detailWork.DirectoryCalls.ShouldBe(0);
            detailWork.Commands.ShouldBeEmpty();
            var (catalogFailure, catalogWork) = await harness.Store.ObserveHttpAsync(http, staff, catalogPath, body: null, ct).ConfigureAwait(true);
            AssertUnavailable(catalogFailure, CommerceTestConfiguration.SharedOfferId, CommerceTestConfiguration.DedicatedOfferId);
            catalogWork.Grants.ShouldHaveSingleItem().Failed.ShouldBeTrue();
            catalogWork.DirectoryCalls.ShouldBe(0);
            catalogWork.Commands.ShouldBeEmpty();
            var (searchFailure, searchWork) = await harness.Store.ObserveHttpAsync(http, staff, "/v1/admin/commerce/organizations?name=Commerce", body: null, ct).ConfigureAwait(true);
            AssertUnavailable(searchFailure, "Commerce tenant");
            searchWork.Grants.ShouldHaveSingleItem().Failed.ShouldBeTrue();
            searchWork.DirectoryCalls.ShouldBe(0);
            searchWork.Commands.ShouldBeEmpty();
            var (decisionFailure, failedDecisionWork) = await harness.Store.ObserveHttpAsync(
                http,
                staff,
                detail + "/decision",
                new JsonObject { ["decision"] = "approve", ["reason"] = "must-not-run", ["expectedRevision"] = 1u },
                ct).ConfigureAwait(true);
            AssertUnavailable(decisionFailure, checkout.OrderId.ToString("D"));
            failedDecisionWork.Grants.ShouldHaveSingleItem().Failed.ShouldBeTrue();
            failedDecisionWork.DirectoryCalls.ShouldBe(0);
            failedDecisionWork.Commands.ShouldBeEmpty();
        }
        finally
        {
            harness.Store.FailGrantReads = false;
        }

        (await SnapshotAsync(harness, checkout.OrderId, ct).ConfigureAwait(true)).ShouldBe(snapshot);

        harness.Store.OrganizationDirectoryFailure = tenantId => string.Equals(tenantId, keycloak.TenantTwoId.ToString("D"), StringComparison.Ordinal);
        try
        {
            var (searchFailure, searchWork) = await harness.Store.ObserveHttpAsync(http, staff, "/v1/admin/commerce/organizations?name=Commerce", body: null, ct).ConfigureAwait(true);
            AssertUnavailable(searchFailure, "Commerce tenant", keycloak.TenantOneId.ToString("D"), keycloak.TenantTwoId.ToString("D"));
            searchWork.Grants.ShouldHaveSingleItem().Failed.ShouldBeFalse();
            searchWork.DirectoryCalls.ShouldBeGreaterThan(0);
            var (queueFailure, queueWork) = await harness.Store.ObserveHttpAsync(http, staff, "/v1/admin/commerce/order-work-queue", body: null, ct).ConfigureAwait(true);
            AssertUnavailable(queueFailure, checkout.OrderId.ToString("D"), "Commerce tenant", keycloak.TenantOneId.ToString("D"));
            queueWork.Grants.ShouldHaveSingleItem().Failed.ShouldBeFalse();
            var (lookupFailure, lookupWork) = await harness.Store.ObserveHttpAsync(http, staff, "/v1/admin/commerce/order-lookup/" + checkout.OrderId.ToString("D"), body: null, ct).ConfigureAwait(true);
            AssertUnavailable(lookupFailure, checkout.OrderId.ToString("D"), "Commerce tenant", keycloak.TenantOneId.ToString("D"));
            lookupWork.Grants.ShouldHaveSingleItem().Failed.ShouldBeFalse();
            lookupWork.Commands.ShouldBeEmpty();
        }
        finally
        {
            harness.Store.OrganizationDirectoryFailure = null;
        }

        var issuedStaff = await harness.AdminTokenAsync(keycloak.StaffFull, ct).ConfigureAwait(true);
        var issuedToken = await issuedStaff.IssueAsync(ct).ConfigureAwait(true);
        var sameToken = new HttpBearer(_ => Task.FromResult(issuedToken));
        var (issuedAllowed, _) = await harness.Store.ObserveHttpAsync(http, sameToken, detail, body: null, ct).ConfigureAwait(true);
        issuedAllowed.Status.ShouldBe(HttpStatusCode.OK, issuedAllowed.Body);
        var (issuedCatalog, issuedCatalogWork) = await harness.Store.ObserveHttpAsync(http, sameToken, catalogPath, body: null, ct).ConfigureAwait(true);
        issuedCatalog.Status.ShouldBe(HttpStatusCode.OK, issuedCatalog.Body);
        AssertAllowedWork(issuedCatalogWork, issuer, keycloak.StaffFull.SubjectId, CommerceAuth.OrdersReadPermission, honestTenantCount: 2, expectedOrdersWork: false);
        issuedCatalogWork.Commands.ShouldBeEmpty();
        _ = await CommerceStaffGrants.RevokeAsync(connection, issuer, keycloak.StaffFull.SubjectId, tenantOne, CommerceAuth.OrdersReadPermission, ct).ConfigureAwait(true);
        var (revokedOne, revokedWork) = await harness.Store.ObserveHttpAsync(http, sameToken, detail, body: null, ct).ConfigureAwait(true);
        revokedOne.Status.ShouldBe(HttpStatusCode.Forbidden, revokedOne.Body);
        revokedOne.Code().ShouldBe(CommerceErrorCodes.Forbidden);
        revokedWork.Grants.ShouldHaveSingleItem().TenantCount.ShouldBe(1);
        revokedWork.DirectoryCalls.ShouldBe(0);
        revokedWork.Commands.ShouldBeEmpty();
        var (revokedCatalog, revokedCatalogWork) = await harness.Store.ObserveHttpAsync(http, sameToken, catalogPath, body: null, ct).ConfigureAwait(true);
        revokedCatalog.Status.ShouldBe(HttpStatusCode.Forbidden, revokedCatalog.Body);
        revokedCatalog.Code().ShouldBe(CommerceErrorCodes.Forbidden);
        revokedCatalogWork.Grants.ShouldHaveSingleItem().TenantCount.ShouldBe(1);
        revokedCatalogWork.DirectoryCalls.ShouldBe(0);
        revokedCatalogWork.Commands.ShouldBeEmpty();
        var (remaining, remainingWork) = await harness.Store.ObserveHttpAsync(http, staff, $"/v1/admin/commerce/tenants/{keycloak.TenantTwoId:D}/orders", body: null, ct).ConfigureAwait(true);
        remaining.Status.ShouldBe(HttpStatusCode.OK, remaining.Body);
        remainingWork.Grants.ShouldHaveSingleItem().TenantCount.ShouldBe(1);
        remainingWork.DirectoryCalls.ShouldBeGreaterThan(0);
        remainingWork.Commands.ShouldContain(command => command.ReadContext);

        var removed = await CommerceStaffGrants.RevokeSubjectAsync(connection, issuer, keycloak.StaffFull.SubjectId, ct).ConfigureAwait(true);
        removed.ShouldBe(5);
        var (revokedAll, allWork) = await harness.Store.ObserveHttpAsync(http, staff, detail, body: null, ct).ConfigureAwait(true);
        revokedAll.Status.ShouldBe(HttpStatusCode.Forbidden, revokedAll.Body);
        revokedAll.Code().ShouldBe(CommerceErrorCodes.Forbidden, revokedAll.Body);
        allWork.Grants.ShouldHaveSingleItem().TenantCount.ShouldBe(0);
        allWork.DirectoryCalls.ShouldBe(0);
        allWork.Commands.ShouldBeEmpty();
        var (revokedDecision, decisionWork) = await harness.Store.ObserveHttpAsync(
            http,
            staff,
            detail + "/decision",
            new JsonObject { ["decision"] = "approve", ["reason"] = "must-not-run", ["expectedRevision"] = 1u },
            ct).ConfigureAwait(true);
        revokedDecision.Status.ShouldBe(HttpStatusCode.Forbidden, revokedDecision.Body);
        decisionWork.Grants.ShouldHaveSingleItem().TenantCount.ShouldBe(0);
        decisionWork.DirectoryCalls.ShouldBe(0);
        decisionWork.Commands.ShouldBeEmpty();
        (await SnapshotAsync(harness, checkout.OrderId, ct).ConfigureAwait(true)).ShouldBe(snapshot);
    }

    /// <summary>The actual pre-grant migration upgrades a populated Orders schema without changing existing rows or creating implicit grants.</summary>
    /// <returns>The upgrade assertion task.</returns>
    [Fact]
    public async Task PreGrantMigrationUpgradePreservesOrdersAndCreatesNoImplicitGrants()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var harness = await OrdersHarness.StartAsync(keycloak, ct, databases, backgroundWorkers: false).ConfigureAwait(true);
        using var http = harness.Http();
        var checkout = await OrdersFlow.CreatePayableOrderAsync(
            harness,
            http,
            await harness.CustomerTokenAsync(keycloak.CustomerA, ct).ConfigureAwait(true),
            CommerceTestConfiguration.SharedOfferId,
            [],
            ct).ConfigureAwait(true);
        var snapshot = await SnapshotAsync(harness, checkout.OrderId, ct).ConfigureAwait(true);
        await harness.StopOrdersAsync(ct).ConfigureAwait(true);
        var connection = harness.Postgres.Orders.ConnectionString;
        foreach (var sql in new[]
        {
            "DROP FUNCTION IF EXISTS orders_authorization.revoke_staff_subject(text, text, text, text)",
            "DROP FUNCTION IF EXISTS orders_authorization.revoke_staff_permission(text, text, text, text, text, text)",
            "DROP FUNCTION IF EXISTS orders_authorization.grant_staff_permission(text, text, text, text, text, text)",
            """DROP TABLE IF EXISTS orders_authorization."StaffGrantAudit" """,
            """DROP TABLE IF EXISTS orders_authorization."StaffGrants" """,
            "DROP SCHEMA IF EXISTS orders_authorization",
        })
        {
            _ = await Db.ExecuteAsync(connection, sql, ct).ConfigureAwait(true);
        }

        (await Db.ExecuteAsync(connection, """DELETE FROM "__EFMigrationsHistory" WHERE "MigrationId" = $1""", ct, StaffGrantsMigration).ConfigureAwait(true)).ShouldBe(1);
        (await Db.ScalarAsync(connection, "SELECT (to_regclass('orders_authorization.\"StaffGrants\"') IS NULL)::int", ct).ConfigureAwait(true)).ShouldBe(1);
        await harness.MigrateOrdersAsync(ct).ConfigureAwait(true);
        (await Db.ScalarAsync(connection, "SELECT (to_regclass('orders_authorization.\"StaffGrants\"') IS NOT NULL)::int", ct).ConfigureAwait(true)).ShouldBe(1);
        (await Db.ScalarAsync(connection, "SELECT (to_regclass('orders_authorization.\"StaffGrantAudit\"') IS NOT NULL)::int", ct).ConfigureAwait(true)).ShouldBe(1);
        (await Db.ScalarAsync(connection, "SELECT (to_regprocedure('orders_authorization.grant_staff_permission(text,text,text,text,text,text)') IS NOT NULL)::int", ct).ConfigureAwait(true)).ShouldBe(1);
        (await Db.ScalarAsync(connection, """SELECT count(*) FROM orders_authorization."StaffGrants" """, ct).ConfigureAwait(true)).ShouldBe(0);
        (await Db.ScalarAsync(connection, """SELECT count(*) FROM orders_authorization."StaffGrantAudit" """, ct).ConfigureAwait(true)).ShouldBe(0);
        (await Db.ScalarAsync(connection, """SELECT count(*) FROM "__EFMigrationsHistory" WHERE "MigrationId" = $1""", ct, StaffGrantsMigration).ConfigureAwait(true)).ShouldBe(1);
        (await SnapshotAsync(harness, checkout.OrderId, ct).ConfigureAwait(true)).ShouldBe(snapshot);
        await harness.StartOrdersAsync(ct).ConfigureAwait(true);
    }

    private static async Task<Checkout> CreatePaidOrderAsync(CommerceKeycloakFixture identity, OrdersHarness harness, CommerceHttp http, CancellationToken ct)
    {
        var customer = await harness.CustomerTokenAsync(identity.CustomerA, ct).ConfigureAwait(true);
        var checkout = await OrdersFlow.CreatePayableOrderAsync(harness, http, customer, CommerceTestConfiguration.SharedOfferId, [], ct).ConfigureAwait(true);
        harness.Stripe.MarkPaid(checkout.OrderId, harness.Stripe.Now.AddMonths(1));
        var eventId = "evt_staff_grant_" + checkout.OrderId.ToString("N");
        await OrdersFlow.WebhookAsync(harness, eventId, "checkout.session.completed", checkout.OrderId, "checkout.session", ct).ConfigureAwait(true);
        await OrdersFlow.WaitReceiptCompletedAsync(harness, eventId, ct).ConfigureAwait(true);
        await OrdersFlow.WaitPaymentAsync(harness, checkout.OrderId, ct).ConfigureAwait(true);
        return checkout;
    }

    private static Task<long> AuditCountAsync(OrdersHarness harness, CancellationToken ct) =>
        Db.ScalarAsync(harness.Postgres.Orders.ConnectionString, """SELECT count(*) FROM orders_authorization."StaffGrantAudit" """, ct);

    private static async Task AssertLatestAuditAsync(
        OrdersHarness harness,
        string issuer,
        string subject,
        string tenantId,
        string permission,
        string action,
        bool changed,
        string actor,
        string reason,
        CancellationToken ct)
    {
        var json = await Db.TextAsync(
            harness.Postgres.Orders.ConnectionString,
            """SELECT jsonb_build_object('actor',"Actor",'reason',"Reason",'action',"Action",'changed',"Changed",'issuer',"Issuer",'subject',"Subject",'tenant',"TenantId",'permission',"Permission")::text FROM orders_authorization."StaffGrantAudit" ORDER BY "Id" DESC LIMIT 1""",
            ct).ConfigureAwait(true);
        using var document = JsonDocument.Parse(json.ShouldNotBeNull());
        var root = document.RootElement;
        root.GetProperty("actor").GetString().ShouldBe(actor);
        root.GetProperty("reason").GetString().ShouldBe(reason);
        root.GetProperty("action").GetString().ShouldBe(action);
        root.GetProperty("changed").GetBoolean().ShouldBe(changed);
        root.GetProperty("issuer").GetString().ShouldBe(issuer);
        root.GetProperty("subject").GetString().ShouldBe(subject);
        root.GetProperty("tenant").GetString().ShouldBe(tenantId);
        root.GetProperty("permission").GetString().ShouldBe(permission);
    }

    private static void AssertAllowedWork(
        OrdersStoreObserver.RequestWork work,
        string issuer,
        string subject,
        string permission,
        int honestTenantCount,
        bool expectedOrdersWork)
    {
        var grant = work.Grants.ToArray().ShouldHaveSingleItem();
        grant.Issuer.ShouldBe(issuer);
        grant.Subject.ShouldBe(subject);
        grant.Permission.ShouldBe(permission);
        grant.Failed.ShouldBeFalse();
        grant.TenantCount.ShouldBe(honestTenantCount);
        work.DirectoryCalls.ShouldBeGreaterThan(0);
        var directorySequence = work.DirectorySequences.Min();
        directorySequence.ShouldBeGreaterThan(grant.StartSequence);
        if (expectedOrdersWork)
        {
            var orders = work.Commands.Where(command => command.CommandText.Contains(OrdersStoreObserver.OrdersTable, StringComparison.Ordinal)).ToArray();
            orders.ShouldNotBeEmpty();
            orders.Min(static command => command.Sequence).ShouldBeGreaterThan(directorySequence);
        }
    }

    private static void AssertUnavailable(ApiResponse response, params string[] secrets)
    {
        response.Status.ShouldBe(HttpStatusCode.ServiceUnavailable, response.Body);
        response.Code().ShouldBe(CommerceErrorCodes.DependencyUnavailable);
        response.IsProblem().ShouldBeTrue();
        foreach (var secret in secrets)
        {
            response.Body.ShouldNotContain(secret);
        }
    }

    private static async Task AssertAuditActorAsync(OrdersHarness harness, Guid orderId, string actorId, string reason, CancellationToken ct)
    {
        var json = await Db.TextAsync(
            harness.Postgres.Orders.ConnectionString,
            """SELECT jsonb_build_object('actor',"ActorId",'reason',"Reason")::text FROM orders."OrderAudit" WHERE "OrderId" = $1 AND "Reason" = $2 ORDER BY "OccurredAt" DESC LIMIT 1""",
            ct,
            orderId,
            reason).ConfigureAwait(true);
        using var document = JsonDocument.Parse(json.ShouldNotBeNull());
        document.RootElement.GetProperty("actor").GetString().ShouldBe(actorId);
        document.RootElement.GetProperty("reason").GetString().ShouldBe(reason);
    }

    private static async Task<string> SnapshotAsync(OrdersHarness harness, Guid orderId, CancellationToken ct)
    {
        const string sql = "SELECT jsonb_build_object('order', to_jsonb(o), " +
            """'audit', (SELECT jsonb_agg(a ORDER BY a."Id") FROM orders."OrderAudit" a WHERE a."OrderId" = o."Id"), """ +
            """'probes', (SELECT jsonb_agg(p ORDER BY p."Id") FROM orders."PlacementProbeWork" p WHERE p."OrderId" = o."Id"))::text """ +
            """FROM orders."Orders" o WHERE o."Id" = $1""";
        return (await Db.TextAsync(harness.Postgres.Orders.ConnectionString, sql, ct, orderId).ConfigureAwait(true)).ShouldNotBeNull();
    }
}
#pragma warning restore MA0051
