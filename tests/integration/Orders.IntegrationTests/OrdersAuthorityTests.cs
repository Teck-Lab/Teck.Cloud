using System.Net;
using System.Text.Json.Nodes;
using Grpc.Core;
using Microsoft.IdentityModel.JsonWebTokens;
using Npgsql;
using Shouldly;
using Teck.Cloud.Commerce.Contracts;
using Xunit;
using OrdersV2 = Teck.Cloud.Commerce.Orders.V2;

#pragma warning disable CA1707 // These names distinguish the Orders-owned witnesses in the extraction inventory.

namespace Orders.IntegrationTests;

/// <summary>Exercises the real Orders listener, Keycloak validation, operation policies and tenant scopes.</summary>
/// <param name="keycloak">Shared disposable Keycloak server.</param>
/// <param name="shared">The shared Orders app fixture.</param>
[Collection<OrdersSuite>]
public sealed class OrdersAuthorityTests(CommerceKeycloakFixture keycloak, OrdersHarnessFixture shared) : IClassFixture<OrdersHarnessFixture>
{
    /// <summary>Missing permissions and malformed RPC bindings must precede protected Orders data access.</summary>
    /// <returns>The boundary witness.</returns>
    [Fact]
    public async Task PrivateRpcsRejectWrongIdentityAndBindingBeforeWork_Orders()
    {
        var ct = TestContext.Current.CancellationToken;
        var harness = shared.Harness;
        var checkout = await ActivateAsync(harness, ct).ConfigureAwait(true);
        var tenant = keycloak.TenantOneId;
        var revision = await OrdersFlow.DesiredRevisionAsync(harness, checkout.OrderId, ct).ConfigureAwait(true);
        var allowed = await harness.LicensingWorkloadTokenAsync(ct).ConfigureAwait(true);
        var wrongParty = await keycloak.WrongOrdersWorkloadTokenAsync(ct).ConfigureAwait(true);
        var wrongRole = await keycloak.LicensingWorkloadTokenWithoutEntitlementAsync(ct).ConfigureAwait(true);
        var wrongAudience = await OrdersFlow.WorkloadTokenAsync(keycloak, ct).ConfigureAwait(true);
        var wrongIssuer = await keycloak.SecondRealmLicensingWorkloadTokenAsync(ct).ConfigureAwait(true);
        var initial = await SnapshotAsync(harness, checkout.OrderId, ct).ConfigureAwait(true);
        var count = harness.Licenses.Calls(checkout.OrderId).Count;
        var request = EntitlementRequest(tenant, checkout, revision);
        using var channel = harness.Grpc();
        var client = new OrdersV2.Orders.OrdersClient(channel);
        var (positive, work) = await harness.Store.ObserveAsync(scope => CallAsync(Bind(allowed, tenant), scope), ct).ConfigureAwait(true);
        positive.Eligible.ShouldBeTrue();
        work.DirectoryCalls.ShouldBeGreaterThan(0);
        work.Commands.ShouldContain(command => command.IsRead && command.ContainsParameter(checkout.OrderId));
        work.Commands.ShouldAllBe(command => command.IsRead);
        await DeniedAsync(Bind(token: null, tenant), StatusCode.Unauthenticated, CommerceErrorCodes.Unauthenticated).ConfigureAwait(true);
        await DeniedAsync(Bind(wrongIssuer, tenant), StatusCode.Unauthenticated, CommerceErrorCodes.Unauthenticated).ConfigureAwait(true);
        await DeniedAsync(Bind(wrongAudience, tenant), StatusCode.Unauthenticated, CommerceErrorCodes.Unauthenticated).ConfigureAwait(true);
        await DeniedAsync(Bind(wrongParty, tenant), StatusCode.PermissionDenied, CommerceErrorCodes.Forbidden).ConfigureAwait(true);
        await DeniedAsync(Bind(wrongRole, tenant), StatusCode.PermissionDenied, CommerceErrorCodes.Forbidden).ConfigureAwait(true);
        await DeniedAsync(RemoveTenant(Bind(allowed, tenant)), StatusCode.InvalidArgument, CommerceErrorCodes.InvalidRequest).ConfigureAwait(true);
        await DeniedAsync(DuplicateTenant(Bind(allowed, tenant), tenant), StatusCode.InvalidArgument, CommerceErrorCodes.InvalidRequest).ConfigureAwait(true);

        // Valid, authorized metadata establishes a scope before the service compares the body tenant.
        await DeniedAsync(Bind(allowed, keycloak.TenantTwoId), StatusCode.InvalidArgument, CommerceErrorCodes.InvalidRequest, expectedDirectoryCalls: 1).ConfigureAwait(true);

        Metadata Bind(string? token, Guid scope)
        {
            return OrdersFlow.BindingHeaders(token, scope, checkout.OrderId, checkout.SubscriptionId, revision);
        }

        async Task<OrdersV2.CheckCurrentEntitlementResponse> CallAsync(Metadata headers, string scope)
        {
            headers.Add(OrdersStoreObserver.RequestHeader, scope);
            return await client.CheckCurrentEntitlementAsync(request, headers, cancellationToken: ct).ConfigureAwait(true);
        }

        async Task DeniedAsync(Metadata headers, StatusCode status, string code, int expectedDirectoryCalls = 0)
        {
            var (error, observed) = await harness.Store.ObserveAsync(
                scope => Should.ThrowAsync<RpcException>(() => CallAsync(headers, scope)), ct).ConfigureAwait(true);
            error.StatusCode.ShouldBe(status);
            CommerceRpc.ErrorCode(error).ShouldBe(code);
            observed.Commands.ShouldBeEmpty();
            harness.Licenses.Calls(checkout.OrderId).Count.ShouldBe(count);
            (await SnapshotAsync(harness, checkout.OrderId, ct).ConfigureAwait(true)).ShouldBe(initial);
            observed.DirectoryCalls.ShouldBe(expectedDirectoryCalls);
        }
    }

    /// <summary>Orders challenges same-realm credentials carrying the wrong audience or authorized party.</summary>
    /// <returns>The audience and authorized-party witness.</returns>
    [Fact]
    public async Task PrivateSchemesRejectWrongAudienceAndAuthorizedPartyBeforeHandler_Orders()
    {
        var ct = TestContext.Current.CancellationToken;
        var harness = shared.Harness;
        using var http = harness.Http();
        var owned = await harness.CustomerTokenAsync(keycloak.CustomerA, ct).ConfigureAwait(true);
        var checkout = await OrdersFlow.CreatePayableOrderAsync(harness, http, owned, CommerceTestConfiguration.SharedOfferId, [], ct).ConfigureAwait(true);
        var delegated = await harness.AdminTokenAsync(keycloak.StaffFull, ct).ConfigureAwait(true);
        var wrongParty = await keycloak.StaffTokenAsync(keycloak.StaffFull, ct).ConfigureAwait(true);
        var wrongAudience = await OrdersFlow.WorkloadTokenAsync(keycloak, ct).ConfigureAwait(true);
        var path = OrdersFlow.AdminPath(keycloak.TenantOneId, checkout.OrderId);
        var start = harness.Store.Sequence;
        (await http.GetAsync(path, delegated, ct).ConfigureAwait(true)).Status.ShouldBe(HttpStatusCode.OK);
        harness.Store.CorrelatedReads(start, checkout.OrderId).ShouldNotBeEmpty();
        foreach (var token in new[] { wrongParty, wrongAudience })
        {
            var before = harness.Store.Sequence;
            (await http.GetAsync(path, token, ct).ConfigureAwait(true)).Status.ShouldBe(HttpStatusCode.Unauthorized);
            harness.Store.CorrelatedReads(before, checkout.OrderId).ShouldBeEmpty();
        }
    }

    /// <summary>Internal permissions do not authorize an arbitrary same-realm client.</summary>
    /// <returns>The workload authorization witness.</returns>
    [Fact]
    public async Task InternalPoliciesRequireDesignatedWorkloads_Orders()
    {
        var ct = TestContext.Current.CancellationToken;
        var harness = shared.Harness;
        var token = await OrdersFlow.ClientCredentialsTokenAsync(keycloak, keycloak.WrongClientId, keycloak.WrongClientSecret, CommerceAuth.OrdersGrpcAudience, ct).ConfigureAwait(true);
        var jwt = new JsonWebToken(token);
        jwt.GetClaim("azp").Value.ShouldBe(keycloak.WrongClientId);
        jwt.Audiences.ShouldContain(audience => string.Equals(audience, CommerceAuth.OrdersGrpcAudience, StringComparison.Ordinal));
        jwt.GetClaim("resource_access").Value.ShouldContain(CommerceAuth.EntitlementCheckPermission);
        var checkout = await ActivateAsync(harness, ct).ConfigureAwait(true);
        var generation = await OrdersFlow.DesiredRevisionAsync(harness, checkout.OrderId, ct).ConfigureAwait(true);
        var window = harness.Store.Sequence;
        var error = await Should.ThrowAsync<RpcException>(() => OrdersFlow.CheckEntitlementAsync(harness, token, keycloak.TenantOneId, checkout.OrderId, checkout.SubscriptionId, generation, ct)).ConfigureAwait(true);
        error.StatusCode.ShouldBe(StatusCode.Unauthenticated);
        harness.Store.CorrelatedReads(window, checkout.OrderId).ShouldBeEmpty();
        var allowed = await harness.LicensingWorkloadTokenAsync(ct).ConfigureAwait(true);
        (await OrdersFlow.CheckEntitlementAsync(harness, allowed, keycloak.TenantOneId, checkout.OrderId, checkout.SubscriptionId, generation, ct).ConfigureAwait(true)).ShouldBeTrue();
        harness.Store.CorrelatedReads(window, checkout.OrderId).ShouldNotBeEmpty();
    }

    /// <summary>Customer ingress and exchange tokens cannot access any of the four admin routes.</summary>
    /// <returns>The admin route denial matrix.</returns>
    [Fact]
    public async Task AdminOperationsDenyCustomerIngressAndDelegatedIdentity_Orders()
    {
        var ct = TestContext.Current.CancellationToken;
        var harness = shared.Harness;
        var login = await keycloak.CustomerTokenAsync(keycloak.CustomerA, ct).ConfigureAwait(true);
        var delegated = new HttpBearer(token => harness.CustomerOrdersTokenAsync(login.AccessToken, keycloak.CustomerA, token));
        var staff = await harness.AdminTokenAsync(keycloak.StaffFull, ct).ConfigureAwait(true);
        using var http = harness.Http();
        var checkout = await OrdersFlow.CreatePayableOrderAsync(harness, http, delegated, CommerceTestConfiguration.SharedOfferId, [], ct).ConfigureAwait(true);
        await AssertAdminDeniedAsync(harness, http, login.AccessToken, checkout.OrderId, HttpStatusCode.Unauthorized, ct).ConfigureAwait(true);
        await AssertAdminDeniedAsync(harness, http, delegated, checkout.OrderId, HttpStatusCode.Forbidden, ct).ConfigureAwait(true);

        (await http.GetAsync("/v1/commerce/orders", staff, ct).ConfigureAwait(true)).Status.ShouldBeOneOf(HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden);
        const string malformed = "/v1/admin/commerce/tenants/not-a-uuid/orders";
        (await http.GetAsync(malformed, delegated, ct).ConfigureAwait(true)).Status.ShouldBeOneOf(HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden);
        var staffMalformed = await http.GetAsync(malformed, staff, ct).ConfigureAwait(true);
        staffMalformed.Status.ShouldBe(HttpStatusCode.BadRequest);
        staffMalformed.Code().ShouldBe(CommerceErrorCodes.InvalidRequest);
        const string malformedCatalog = "/v1/admin/commerce/tenants/not-a-uuid/catalog";
        var staffMalformedCatalog = await http.GetAsync(malformedCatalog, staff, ct).ConfigureAwait(true);
        staffMalformedCatalog.Status.ShouldBe(HttpStatusCode.BadRequest);
        staffMalformedCatalog.Code().ShouldBe(CommerceErrorCodes.InvalidRequest);
    }

    /// <summary>Routed v1 denials use Problem Details for accepted version casing while unknown paths stay ordinary 404s.</summary>
    /// <returns>The routed Problem Details assertions.</returns>
    [Fact]
    public async Task RoutedV1DenialsUseProblemDetailsAcrossVersionCasing_Orders()
    {
        var ct = TestContext.Current.CancellationToken;
        var harness = shared.Harness;
        using var http = harness.Http();
        var staff = await harness.AdminTokenAsync(keycloak.StaffFull, ct).ConfigureAwait(true);

        var unauthenticated = await http.SendAsync(HttpMethod.Get, "/V1/commerce/catalog", token: null, body: null, ct).ConfigureAwait(true);
        unauthenticated.Status.ShouldBe(HttpStatusCode.Unauthorized, unauthenticated.Body);
        unauthenticated.MediaType.ShouldBe("application/problem+json");
        unauthenticated.Code().ShouldBe(CommerceErrorCodes.Unauthenticated);

        var malformed = await http.GetAsync("/V1/admin/commerce/tenants/not-a-uuid/catalog", staff, ct).ConfigureAwait(true);
        malformed.Status.ShouldBe(HttpStatusCode.BadRequest, malformed.Body);
        malformed.MediaType.ShouldBe("application/problem+json");
        malformed.Code().ShouldBe(CommerceErrorCodes.InvalidRequest);

        var unknown = await http.SendAsync(HttpMethod.Get, "/v1/commerce/not-a-route", token: null, body: null, ct).ConfigureAwait(true);
        unknown.Status.ShouldBe(HttpStatusCode.NotFound);
        unknown.MediaType.ShouldNotBe("application/problem+json", StringComparer.Ordinal);
    }

    /// <summary>A real, successfully exchanged roleless staff token is rejected before Orders business work.</summary>
    /// <returns>The same-realm role denial matrix.</returns>
    [Fact]
    public async Task SameRealmStaffWithoutRolesIsDeniedAtEveryCommerceBoundary_Orders()
    {
        var ct = TestContext.Current.CancellationToken;
        var harness = shared.Harness;
        var checkout = await ActivateAsync(harness, ct).ConfigureAwait(true);
        var roleless = await harness.AdminOrdersTokenAsync(await keycloak.StaffTokenWithoutRolesAsync(ct).ConfigureAwait(true), ct).ConfigureAwait(true);
        var claims = new JsonWebToken(roleless);
        claims.Issuer.ShouldBe(keycloak.Issuer.AbsoluteUri);
        claims.Subject.ShouldBe(keycloak.StaffNoRoles.SubjectId);
        claims.GetClaim("azp").Value.ShouldBe(keycloak.AdminEdgeClientId);
        claims.Audiences.ShouldContain(audience => string.Equals(audience, CommerceAuth.OrdersHttpAudience, StringComparison.Ordinal));
        using var http = harness.Http();
        await AssertAdminDeniedAsync(harness, http, roleless, checkout.OrderId, HttpStatusCode.Forbidden, ct).ConfigureAwait(true);
        await AssertForeignCredentialAsync(harness, checkout, roleless, ct).ConfigureAwait(true);
    }

#pragma warning disable MA0051 // The ingress-only denial and positive staff control share one scenario.
    /// <summary>Gateway grants alone cannot authorize any delegated staff operation, even before tenant binding.</summary>
    /// <returns>The five denied operations and their authorized controls.</returns>
    [Fact]
    public async Task IngressOnlyStaffIsDeniedBeforeTenantBindingAtOrders()
    {
        var ct = TestContext.Current.CancellationToken;
        var harness = shared.Harness;
        using var http = harness.Http();
        var customer = await harness.CustomerTokenAsync(keycloak.CustomerA, ct).ConfigureAwait(true);
        var checkout = await OrdersFlow.CreatePayableOrderAsync(harness, http, customer, CommerceTestConfiguration.SharedOfferId, [], ct).ConfigureAwait(true);
        harness.Stripe.MarkPaid(checkout.OrderId, harness.Stripe.Now.AddMonths(1));
        var paidEvent = "evt_ingress_only_" + checkout.OrderId.ToString("N");
        await OrdersFlow.WebhookAsync(harness, paidEvent, "checkout.session.completed", checkout.OrderId, "checkout.session", ct).ConfigureAwait(true);
        await OrdersFlow.WaitReceiptCompletedAsync(harness, paidEvent, ct).ConfigureAwait(true);
        await OrdersFlow.WaitPaymentAsync(harness, checkout.OrderId, ct).ConfigureAwait(true);
        var ingress = await keycloak.StaffTokenIngressOnlyAsync(ct).ConfigureAwait(true);
        var delegated = await OrdersFlow.AdminOrdersTokenAsync(keycloak, ingress, ct).ConfigureAwait(true);
        AssertIngressOnlyProfile(ingress, delegated);
        var wrongResource = await harness.AdminTokenAsync(keycloak.StaffWrongResource, ct).ConfigureAwait(true);
        var staff = await harness.AdminTokenAsync(keycloak.StaffFull, ct).ConfigureAwait(true);
        var detail = OrdersFlow.AdminPath(keycloak.TenantOneId, checkout.OrderId);
        var list = detail[..detail.LastIndexOf('/', StringComparison.Ordinal)];
        var target = new AdminTarget(harness, http, checkout.OrderId, delegated, staff);
        const string malformed = "/v1/admin/commerce/tenants/not-a-uuid/orders";
        await AssertDeniedBeforeBindingAsync(target, malformed, body: null, ct).ConfigureAwait(true);
        (await http.GetAsync(malformed, staff, ct).ConfigureAwait(true)).Status.ShouldBe(HttpStatusCode.BadRequest);
        const string malformedCatalog = "/v1/admin/commerce/tenants/not-a-uuid/catalog";
        (await http.GetAsync(malformedCatalog, staff, ct).ConfigureAwait(true)).Status.ShouldBe(HttpStatusCode.BadRequest);
        var (umaDenied, umaWork) = await harness.Store.ObserveHttpAsync(http, wrongResource, detail, body: null, ct).ConfigureAwait(true);
        umaDenied.Status.ShouldBe(HttpStatusCode.Forbidden, umaDenied.Body);
        umaDenied.Code().ShouldBe(CommerceErrorCodes.Forbidden);
        umaWork.DirectoryCalls.ShouldBe(0);
        umaWork.Commands.ShouldBeEmpty();
        var catalogPath = AdminCatalogPath(keycloak.TenantOneId);
        var deniedCatalog = await http.GetAsync(catalogPath, target.IngressOnly, ct).ConfigureAwait(true);
        deniedCatalog.Status.ShouldBe(HttpStatusCode.Forbidden, deniedCatalog.Body);
        deniedCatalog.Body.ShouldNotContain(CommerceTestConfiguration.SharedOfferId);
        var allowedCatalog = await http.GetAsync(catalogPath, staff, ct).ConfigureAwait(true);
        allowedCatalog.Status.ShouldBe(HttpStatusCode.OK, allowedCatalog.Body);
        var catalogOffers = allowedCatalog.Json()["offers"]!.AsArray();
        catalogOffers.ShouldContain(offer => string.Equals((string?)offer!["offerId"], CommerceTestConfiguration.SharedOfferId, StringComparison.Ordinal)
            && string.Equals((string?)offer["productFamilyId"], CommerceTestConfiguration.FixtureProductFamilyId, StringComparison.Ordinal));
        var page = await AssertAdminOperationAsync(target, list, body: null, ct).ConfigureAwait(true);
        page["items"]!.AsArray().ShouldContain(item => item!["orderId"]!.GetValue<Guid>() == checkout.OrderId);
        var order = await AssertAdminOperationAsync(target, detail, body: null, ct).ConfigureAwait(true);
        order["orderId"]!.GetValue<Guid>().ShouldBe(checkout.OrderId);
        var decision = new JsonObject
        {
            ["decision"] = "approve",
            ["reason"] = "staff-approval",
            ["expectedRevision"] = order["revision"]!.GetValue<uint>(),
        };
        var approved = await AssertAdminOperationAsync(target, detail + "/decision", decision, ct).ConfigureAwait(true);
        approved["approval"]!["status"]!.GetValue<string>().ShouldBe("approved");
        var binding = new PlacementBinding(keycloak.TenantOneId, checkout.OrderId, checkout.SubscriptionId, CommerceTestConfiguration.SharedPlacementId);
        await CommercePostgresFixture.BindPlacementAsync(harness.Postgres.SharedTarget, binding, ct).ConfigureAwait(true);
        var evidence = new JsonObject
        {
            ["placementId"] = binding.PlacementId.ToString("D"),
            ["evidenceReference"] = "staff-placement",
            ["expectedRevision"] = approved["revision"]!.GetValue<uint>(),
        };
        var recorded = await AssertAdminOperationAsync(target, detail + "/placement-evidence", evidence, ct).ConfigureAwait(true);
        recorded["fulfillment"]!["evidenceReference"]!.GetValue<string>().ShouldBe("staff-placement");
    }
#pragma warning restore MA0051

    /// <summary>Independently signed second-realm identities cannot access Orders HTTP or RPC.</summary>
    /// <returns>The foreign-issuer denial matrix.</returns>
    [Fact]
    public async Task SecondRealmSignedTokenIsDeniedOnEveryCommerceBoundary_Orders()
    {
        var ct = TestContext.Current.CancellationToken;
        var harness = shared.Harness;
        var checkout = await ActivateAsync(harness, ct).ConfigureAwait(true);
        var staff = await keycloak.SecondRealmStaffTokenAsync(ct).ConfigureAwait(true);
        var customer = await keycloak.SecondRealmStorefrontTokenAsync(ct).ConfigureAwait(true);
        var workload = await keycloak.SecondRealmLicensingWorkloadTokenAsync(ct).ConfigureAwait(true);
        new JsonWebToken(workload).Issuer.ShouldBe(keycloak.SecondRealmIssuer.AbsoluteUri);
        using var http = harness.Http();
        await AssertAdminDeniedAsync(harness, http, staff, checkout.OrderId, HttpStatusCode.Unauthorized, ct).ConfigureAwait(true);
        var before = harness.Store.Sequence;
        var detail = await http.GetAsync("/v1/commerce/orders/" + checkout.OrderId.ToString("D"), customer, ct).ConfigureAwait(true);
        detail.Status.ShouldBe(HttpStatusCode.Unauthorized);
        harness.Store.CorrelatedReads(before, checkout.OrderId).ShouldBeEmpty();
        await AssertForeignCredentialAsync(harness, checkout, workload, ct).ConfigureAwait(true);
    }

    /// <summary>Changing primary eligibility defeats a stale requested generation.</summary>
    /// <returns>The authoritative read and stale-generation witness.</returns>
    [Fact]
    public async Task EntitlementUsesCurrentPrimaryGeneration_Orders()
    {
        var ct = TestContext.Current.CancellationToken;
        var harness = shared.Harness;
        var checkout = await ActivateAsync(harness, ct).ConfigureAwait(true);
        var tenant = keycloak.TenantOneId;
        var workload = await harness.LicensingWorkloadTokenAsync(ct).ConfigureAwait(true);
        var before = await OrdersFlow.DesiredRevisionAsync(harness, checkout.OrderId, ct).ConfigureAwait(true);
        (await OrdersFlow.CheckEntitlementAsync(harness, workload, tenant, checkout.OrderId, checkout.SubscriptionId, before, ct).ConfigureAwait(true)).ShouldBeTrue();
        var staff = await harness.AdminTokenAsync(keycloak.StaffFull, ct).ConfigureAwait(true);
        var customer = await harness.CustomerTokenAsync(keycloak.CustomerA, ct).ConfigureAwait(true);
        using var http = harness.Http();
        var active = await OrdersFlow.CustomerOrderAsync(http, customer, checkout.OrderId, ct).ConfigureAwait(true);
        _ = active["license"].ShouldNotBeNull();
        await harness.StopOrdersAsync(ct).ConfigureAwait(true);
        var staleReadConnection = await CloneOrdersDatabaseAsync(harness.Postgres.Orders, ct).ConfigureAwait(true);
        await harness.RestartOrdersWithReadConnectionAsync(staleReadConnection, ct).ConfigureAwait(true);
        try
        {
            _ = await OrdersFlow.RecordEvidenceAsync(harness, http, staff, tenant, checkout.OrderId, checkout.SubscriptionId, "shared", "replacement-evidence", ct).ConfigureAwait(true);
            (await OrdersFlow.DesiredRevisionAsync(harness, checkout.OrderId, ct).ConfigureAwait(true)).ShouldBeGreaterThan(before);
            (await Db.ScalarAsync(staleReadConnection, """SELECT "DesiredRevision" FROM orders."Orders" WHERE "Id" = $1""", ct, checkout.OrderId).ConfigureAwait(true)).ShouldBe(before);
            (await OrdersFlow.CustomerOrderAsync(http, customer, checkout.OrderId, ct).ConfigureAwait(true))["status"]!.GetValue<string>().ShouldBe("active");
            var window = harness.Store.Sequence;
            (await OrdersFlow.CheckEntitlementAsync(harness, workload, tenant, checkout.OrderId, checkout.SubscriptionId, before, ct).ConfigureAwait(true)).ShouldBeFalse();
            harness.Store.CorrelatedReads(window, checkout.OrderId).ShouldNotBeEmpty();
        }
        finally
        {
            using var restore = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            await harness.RestartOrdersWithReadConnectionAsync(connection: null, restore.Token).ConfigureAwait(true);
        }
    }

    private static string AdminCatalogPath(Guid tenant) =>
        "/v1/admin/commerce/tenants/" + tenant.ToString("D") + "/catalog";

    private static OrdersV2.CheckCurrentEntitlementRequest EntitlementRequest(Guid tenant, Checkout checkout, uint revision) => new()
    {
        TenantId = tenant.ToString("D"),
        OrderId = checkout.OrderId.ToString("D"),
        SubscriptionId = checkout.SubscriptionId.ToString("D"),
        DesiredRevision = revision,
    };

    private static Metadata RemoveTenant(Metadata metadata)
    {
        _ = metadata.Remove(metadata.Single(entry => string.Equals(entry.Key, CommerceAuth.TenantBindingMetadataKey, StringComparison.Ordinal)));
        return metadata;
    }

    private static Metadata DuplicateTenant(Metadata metadata, Guid tenant)
    {
        metadata.Add(CommerceAuth.TenantBindingMetadataKey, tenant.ToString("D"));
        return metadata;
    }

    private static async Task<string> CloneOrdersDatabaseAsync(PostgresEndpoint primary, CancellationToken ct)
    {
        var cloneName = "orders_stale_" + Guid.NewGuid().ToString("N");
        var admin = new NpgsqlConnectionStringBuilder(primary.AdminConnectionString) { Database = "postgres" };
        var connection = new NpgsqlConnection(admin.ConnectionString);
        await using var connectionLifetime = connection.ConfigureAwait(false);
        await connection.OpenAsync(ct).ConfigureAwait(false);
        var command = connection.CreateCommand();
        await using var commandLifetime = command.ConfigureAwait(false);
        command.CommandText = "SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = $1";
        _ = command.Parameters.AddWithValue(primary.Database);
        _ = await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        command.Parameters.Clear();
        using var identifier = new NpgsqlCommandBuilder();
#pragma warning disable CA2100 // Both identifiers are quoted by Npgsql and come from the disposable fixture.
        command.CommandText = "CREATE DATABASE " + identifier.QuoteIdentifier(cloneName) + " TEMPLATE " + identifier.QuoteIdentifier(primary.Database);
#pragma warning restore CA2100
        _ = await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        await Db.ResetAsync(primary.ConnectionString).ConfigureAwait(false);
        return new NpgsqlConnectionStringBuilder(primary.ConnectionString) { Database = cloneName }.ConnectionString;
    }

    private static async Task<string> SnapshotAsync(OrdersHarness harness, Guid orderId, CancellationToken ct)
    {
        const string sql = "SELECT jsonb_build_object('order', to_jsonb(o), " +
            """'audit', (SELECT jsonb_agg(a ORDER BY a."Id") FROM orders."OrderAudit" a WHERE a."OrderId" = o."Id"), """ +
            """'probes', (SELECT jsonb_agg(p ORDER BY p."Id") FROM orders."PlacementProbeWork" p WHERE p."OrderId" = o."Id"))::text """ +
            """FROM orders."Orders" o WHERE o."Id" = $1""";
        return (await Db.TextAsync(harness.Postgres.Orders.ConnectionString, sql, ct, orderId).ConfigureAwait(false)).ShouldNotBeNull();
    }

    private static async Task<JsonObject> AssertAdminOperationAsync(AdminTarget target, string path, JsonObject? body, CancellationToken ct)
    {
        await AssertDeniedBeforeBindingAsync(target, path, body, ct).ConfigureAwait(false);
        var (response, work) = await target.Harness.Store.ObserveHttpAsync(target.Http, target.Staff, path, body, ct).ConfigureAwait(false);
        response.Status.ShouldBe(HttpStatusCode.OK, response.Body);
        work.DirectoryCalls.ShouldBeGreaterThan(0);
        work.Commands.ShouldContain(command => command.IsRead && command.CommandText.Contains(OrdersStoreObserver.OrdersTable, StringComparison.Ordinal));
        if (body is not null)
        {
            work.Commands.ShouldContain(command => command.CommandText.Contains("UPDATE orders.\"Orders\"", StringComparison.Ordinal));
            work.Commands.ShouldContain(command => command.CommandText.Contains("INSERT INTO orders.\"OrderAudit\"", StringComparison.Ordinal));
        }

        return response.Json().AsObject();
    }

    private static async Task AssertDeniedBeforeBindingAsync(AdminTarget target, string path, JsonObject? body, CancellationToken ct)
    {
        var before = await SnapshotAsync(target.Harness, target.OrderId, ct).ConfigureAwait(false);
        var calls = target.Harness.Licenses.Calls(target.OrderId).Count;
        var (denied, work) = await target.Harness.Store.ObserveHttpAsync(target.Http, target.IngressOnly, path, body, ct).ConfigureAwait(false);
        denied.Status.ShouldBe(HttpStatusCode.Forbidden, denied.Body);
        denied.Body.ShouldNotContain(target.OrderId.ToString("D"));
        work.Commands.ShouldBeEmpty();
        work.DirectoryCalls.ShouldBe(0);
        target.Harness.Licenses.Calls(target.OrderId).Count.ShouldBe(calls);
        (await SnapshotAsync(target.Harness, target.OrderId, ct).ConfigureAwait(false)).ShouldBe(before);
    }

    private void AssertIngressOnlyProfile(string ingress, string delegated)
    {
        var original = new JsonWebToken(ingress);
        original.Issuer.ShouldBe(keycloak.Issuer.AbsoluteUri);
        original.Subject.ShouldBe(keycloak.StaffIngressOnly.SubjectId);
        original.Azp.ShouldBe(CommerceAuth.AdminWebClientId);
        original.Audiences.ShouldContain(CommerceAuth.CommerceAdminGatewayAudience, StringComparer.Ordinal);
        var exchanged = new JsonWebToken(delegated);
        exchanged.Issuer.ShouldBe(original.Issuer);
        exchanged.Subject.ShouldBe(original.Subject);
        exchanged.Azp.ShouldBe(CommerceAuth.AdminEdgeClientId);
        exchanged.Audiences.ShouldContain(CommerceAuth.OrdersHttpAudience, StringComparer.Ordinal);
        var resources = JsonNode.Parse(original.GetClaim("resource_access").Value)!;
        var roles = resources[CommerceAuth.CommerceAdminGatewayAudience]!["roles"]!.AsArray();
        var realm = JsonNode.Parse(exchanged.GetClaim("realm_access").Value)!["roles"]!.AsArray();
        foreach (var role in new[] { CommerceAuth.OrdersReadPermission, CommerceAuth.OrdersDecidePermission, CommerceAuth.PlacementRecordPermission })
        {
            roles.ShouldContain(item => string.Equals((string?)item, role, StringComparison.Ordinal));
            realm.ShouldContain(item => string.Equals((string?)item, role, StringComparison.Ordinal));
        }

        foreach (var token in new[] { original, exchanged })
        {
            if (token.TryGetClaim("resource_access", out var access))
            {
                var orders = JsonNode.Parse(access.Value)?[CommerceAuth.OrdersHttpAudience]?["roles"];
                (orders?.AsArray().Count ?? 0).ShouldBe(0);
            }
        }
    }

    private async Task<Checkout> ActivateAsync(OrdersHarness harness, CancellationToken ct)
    {
        using var http = harness.Http();
        var customer = await harness.CustomerTokenAsync(keycloak.CustomerA, ct).ConfigureAwait(false);
        var staff = await harness.AdminTokenAsync(keycloak.StaffFull, ct).ConfigureAwait(false);
        return await OrdersFlow.ActivateAsync(harness, http, http, keycloak.CustomerA, customer, staff, "shared", [], ct).ConfigureAwait(false);
    }

    private async Task AssertAdminDeniedAsync(OrdersHarness harness, CommerceHttp http, HttpBearer token, Guid orderId, HttpStatusCode expected, CancellationToken ct)
    {
        var snapshot = await SnapshotAsync(harness, orderId, ct).ConfigureAwait(false);
        var start = harness.Store.Sequence;
        var directory = harness.Store.DirectoryCalls;
        var detail = OrdersFlow.AdminPath(keycloak.TenantOneId, orderId);
        var list = detail[..detail.LastIndexOf('/', StringComparison.Ordinal)];
        (HttpMethod Method, string Path)[] operations = [(HttpMethod.Get, list), (HttpMethod.Get, detail),
            (HttpMethod.Post, detail + "/decision"), (HttpMethod.Post, detail + "/placement-evidence"),
            (HttpMethod.Get, AdminCatalogPath(keycloak.TenantOneId)),
            (HttpMethod.Get, "/v1/admin/commerce/organizations?name=Commerce"),
            (HttpMethod.Get, "/v1/admin/commerce/order-lookup/" + orderId.ToString("D")),
            (HttpMethod.Get, "/v1/admin/commerce/order-work-queue"),
            (HttpMethod.Get, "/v1/admin/commerce/tenants/" + keycloak.TenantOneId.ToString("D") + "/workspace"),];
        foreach (var (method, path) in operations)
        {
            var denied = await http.SendAsync(method, path, token, new JsonObject(), ct).ConfigureAwait(false);
            denied.Status.ShouldBe(expected, denied.Body);
            if (denied.Body.Length > 0)
            {
                denied.Code().ShouldBe(expected == HttpStatusCode.Forbidden ? CommerceErrorCodes.Forbidden : CommerceErrorCodes.Unauthenticated);
            }

            denied.Body.ShouldNotContain(orderId.ToString("D"));
        }

        harness.Store.CorrelatedReads(start, orderId).ShouldBeEmpty();
        harness.Store.DirectoryCalls.ShouldBe(directory);
        (await SnapshotAsync(harness, orderId, ct).ConfigureAwait(false)).ShouldBe(snapshot);
    }

    private async Task AssertForeignCredentialAsync(OrdersHarness harness, Checkout order, string token, CancellationToken ct)
    {
        var generation = await OrdersFlow.DesiredRevisionAsync(harness, order.OrderId, ct).ConfigureAwait(false);
        var start = harness.Store.Sequence;
        var denied = await Should.ThrowAsync<RpcException>(() => OrdersFlow.CheckEntitlementAsync(
            harness, token, keycloak.TenantOneId, order.OrderId, order.SubscriptionId, generation, ct)).ConfigureAwait(false);
        denied.StatusCode.ShouldBe(StatusCode.Unauthenticated);
        CommerceRpc.ErrorCode(denied).ShouldBe(CommerceErrorCodes.Unauthenticated);
        harness.Store.CorrelatedReads(start, order.OrderId).ShouldBeEmpty();
    }

    private sealed record AdminTarget(OrdersHarness Harness, CommerceHttp Http, Guid OrderId, string IngressOnly, HttpBearer Staff);
}
