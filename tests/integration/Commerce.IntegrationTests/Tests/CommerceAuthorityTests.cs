using System.Net;
using System.Text.Json.Nodes;
using Commerce.IntegrationTests.Infrastructure;
using Grpc.Core;
using Npgsql;
using Shouldly;
using Teck.Cloud.Commerce.Contracts;
using Xunit;
using LicenseV2 = Teck.Cloud.Commerce.Licensing.V2;

namespace Commerce.IntegrationTests.Tests;

/// <summary>Proves the v2 private workload bindings, tenant delegation and primary-only entitlement reads.</summary>
/// <param name="keycloak">The shared disposable identity provider.</param>
[Collection(CommerceIntegrationSuite.Name)]
public sealed class CommerceAuthorityTests(CommerceKeycloakFixture keycloak)
{
#pragma warning disable SA1202, SA1204 // Public scenarios and static helpers sit beside the private scenarios that use them.
    /// <summary>An unlisted client holding the internal roles and audiences is denied; designated workload clients are accepted.</summary>
    /// <returns>The authorization assertion task.</returns>
    [Fact]
    public async Task InternalPoliciesRequireDesignatedWorkloads()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var stack = await keycloak.StackAsync(cancellationToken).ConfigureAwait(true);
        var tenant = keycloak.TenantOneId;

        var wrongOrdersToken = await CommerceFlow.ClientCredentialsTokenAsync(
            keycloak,
            keycloak.WrongClientId,
            keycloak.WrongClientSecret,
            CommerceAuth.OrdersGrpcAudience,
            cancellationToken).ConfigureAwait(true);
        AssertTokenClaims(
            wrongOrdersToken,
            keycloak.WrongClientId,
            CommerceAuth.OrdersGrpcAudience,
            CommerceAuth.EntitlementCheckPermission);
        var deniedEntitlement = await Should.ThrowAsync<RpcException>(async () =>
        {
            _ = await CommerceFlow.CheckEntitlementAsync(
                stack,
                wrongOrdersToken,
                tenant,
                Guid.NewGuid(),
                Guid.NewGuid(),
                1,
                cancellationToken).ConfigureAwait(false);
        }).ConfigureAwait(true);
        deniedEntitlement.StatusCode.ShouldBe(StatusCode.Unauthenticated);

        var wrongLicenseToken = await CommerceFlow.ClientCredentialsTokenAsync(
            keycloak,
            keycloak.WrongClientId,
            keycloak.WrongClientSecret,
            CommerceAuth.LicensingGrpcAudience,
            cancellationToken).ConfigureAwait(true);
        AssertTokenClaims(
            wrongLicenseToken,
            keycloak.WrongClientId,
            CommerceAuth.LicensingGrpcAudience,
            CommerceAuth.LicenseReadPermission);
        var deniedLicense = await CommerceFlow.GetCurrentLicenseMissWithTokenAsync(
            stack,
            wrongLicenseToken,
            tenant,
            Guid.NewGuid(),
            Guid.NewGuid(),
            1,
            cancellationToken).ConfigureAwait(true);
        deniedLicense.StatusCode.ShouldBe(StatusCode.Unauthenticated);

        await AssertLicensingWorkloadCannotReadLicenseAsync(stack, tenant, cancellationToken).ConfigureAwait(true);
        await AssertDesignatedCallersAcceptedAsync(stack, tenant, cancellationToken).ConfigureAwait(true);
    }

    /// <summary>All nine admin operations deny customer ingress and customer-delegated principals before tenant handling.</summary>
    /// <returns>The nine-operation authorization assertion task.</returns>
    [Fact]
    public async Task AdminOperationsDenyCustomerIngressAndDelegatedIdentity()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var stack = await keycloak.StackAsync(cancellationToken).ConfigureAwait(true);
        var customerToken = (await keycloak.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true)).AccessToken;
        var staffToken = await keycloak.StaffTokenAsync(keycloak.StaffFull, cancellationToken).ConfigureAwait(true);
        var customerDelegated = await CommerceFlow.CustomerOrdersTokenAsync(
            keycloak,
            customerToken,
            keycloak.TenantOneAlias,
            cancellationToken).ConfigureAwait(true);
        var adminDelegated = await CommerceFlow.AdminOrdersTokenAsync(keycloak, staffToken, cancellationToken).ConfigureAwait(true);
        AssertTokenClaims(adminDelegated, keycloak.AdminEdgeClientId, CommerceAuth.OrdersHttpAudience, CommerceAuth.OrdersReadPermission);
        using var orders = new CommerceHttp(stack.OrdersHttpAddress);

        var tenant = keycloak.TenantOneId;
        var orderId = Guid.NewGuid();
        foreach (var (method, path) in AdminOperations(tenant, orderId))
        {
            var ingressDenied = await orders.SendAsync(method, path, customerToken, new JsonObject(), cancellationToken).ConfigureAwait(true);
            ingressDenied.Status.ShouldBeOneOf(HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden);
            var delegatedDenied = await orders.SendAsync(method, path, customerDelegated, new JsonObject(), cancellationToken).ConfigureAwait(true);
            delegatedDenied.Status.ShouldBeOneOf(HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden);
        }

        var customerRoute = await orders.GetAsync("/v1/commerce/orders", adminDelegated, cancellationToken).ConfigureAwait(true);
        customerRoute.Status.ShouldBeOneOf(HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden);

        // Auth precedes tenant parsing: unauthenticated principals never learn that the path is malformed,
        // while the authenticated staff principal reaches the tenant validator and gets invalid_request.
        const string MalformedPath = "/v1/admin/commerce/tenants/not-a-uuid/orders";
        var deniedMalformed = await orders.GetAsync(MalformedPath, customerDelegated, cancellationToken).ConfigureAwait(true);
        deniedMalformed.Status.ShouldBeOneOf(HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden);
        var staffMalformed = await orders.GetAsync(MalformedPath, adminDelegated, cancellationToken).ConfigureAwait(true);
        staffMalformed.Status.ShouldBe(HttpStatusCode.BadRequest);
        staffMalformed.Code().ShouldBe("invalid_request");
    }

    /// <summary>The Licensing workload's Orders-only token cannot authenticate to the private Licensing endpoint.</summary>
    /// <param name="stack">The running real commerce stack.</param>
    /// <param name="tenant">A valid tenant identifier.</param>
    /// <param name="cancellationToken">Operation cancellation.</param>
    /// <returns>The cross-audience denial assertion task.</returns>
    private async Task AssertLicensingWorkloadCannotReadLicenseAsync(
        CommerceStack stack,
        Guid tenant,
        CancellationToken cancellationToken)
    {
        var licensingWorkloadToken = await CommerceFlow.LicensingWorkloadTokenAsync(keycloak, cancellationToken).ConfigureAwait(true);
        AssertTokenClaims(
            licensingWorkloadToken,
            keycloak.LicensingWorkloadClientId,
            CommerceAuth.OrdersGrpcAudience,
            CommerceAuth.EntitlementCheckPermission);

        var denied = await CommerceFlow.GetCurrentLicenseMissWithTokenAsync(
            stack,
            licensingWorkloadToken,
            tenant,
            Guid.NewGuid(),
            Guid.NewGuid(),
            1,
            cancellationToken).ConfigureAwait(true);
        denied.StatusCode.ShouldBeOneOf(StatusCode.Unauthenticated, StatusCode.PermissionDenied);
    }

    /// <summary>The designated Orders workload reads Licensing; the Licensing workload checks Orders entitlement.</summary>
    /// <param name="stack">The running real commerce stack.</param>
    /// <param name="tenant">A valid tenant identifier.</param>
    /// <param name="cancellationToken">Operation cancellation.</param>
    /// <returns>The accepted-call assertion task.</returns>
    private async Task AssertDesignatedCallersAcceptedAsync(
        CommerceStack stack,
        Guid tenant,
        CancellationToken cancellationToken)
    {
        var licensingToken = await CommerceFlow.LicensingWorkloadTokenAsync(keycloak, cancellationToken).ConfigureAwait(true);
        var eligible = await CommerceFlow.CheckEntitlementAsync(
            stack,
            licensingToken,
            tenant,
            Guid.NewGuid(),
            Guid.NewGuid(),
            1,
            cancellationToken).ConfigureAwait(true);
        eligible.ShouldBeFalse();

        var ordersToken = await CommerceFlow.WorkloadTokenAsync(keycloak, cancellationToken).ConfigureAwait(true);
        AssertTokenClaims(
            ordersToken,
            keycloak.OrdersWorkloadClientId,
            CommerceAuth.LicensingGrpcAudience,
            CommerceAuth.LicenseReadPermission,
            CommerceAuth.LicenseVerifyPermission);
        var absentLicense = await CommerceFlow.GetCurrentLicenseMissWithTokenAsync(
            stack,
            ordersToken,
            tenant,
            Guid.NewGuid(),
            Guid.NewGuid(),
            1,
            cancellationToken).ConfigureAwait(true);
        absentLicense.StatusCode.ShouldBe(StatusCode.NotFound);
    }

    /// <summary>A private Licensing call rejects binding metadata whose tenant differs from the requested tenant.</summary>
    /// <returns>The tenant mismatch assertion task.</returns>
    [Fact]
    public async Task BindingTenantMetadataMustMatchRequestedTenant()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var stack = await keycloak.StackAsync(cancellationToken).ConfigureAwait(true);
        var token = await CommerceFlow.WorkloadTokenAsync(keycloak, cancellationToken).ConfigureAwait(true);
        var orderId = Guid.NewGuid();
        var subscriptionId = Guid.NewGuid();

        using var channel = CommerceFlow.LicensingChannel(stack);
        var client = new LicenseV2.Licensing.LicensingClient(channel);
        var denied = await Should.ThrowAsync<RpcException>(async () => await client.GetCurrentLicenseAsync(
            new LicenseV2.GetCurrentLicenseRequest
            {
                TenantId = keycloak.TenantOneId.ToString("D"),
                OrderId = orderId.ToString("D"),
                SubscriptionId = subscriptionId.ToString("D"),
                DesiredRevision = 1,
            },
            CommerceFlow.BindingHeaders(token, keycloak.TenantTwoId, orderId, subscriptionId, 1),
            cancellationToken: cancellationToken).ConfigureAwait(true)).ConfigureAwait(true);
        denied.StatusCode.ShouldBeOneOf(StatusCode.InvalidArgument, StatusCode.PermissionDenied);

        var allowed = await CommerceFlow.GetCurrentLicenseMissWithTokenAsync(
            stack,
            token,
            keycloak.TenantOneId,
            orderId,
            subscriptionId,
            1,
            cancellationToken).ConfigureAwait(true);
        allowed.StatusCode.ShouldBe(StatusCode.NotFound);
    }

    /// <summary>Licensing rejects both v2 RPCs from an eligible-looking but stale orders-read snapshot.</summary>
    /// <returns>The stale-read assertion task.</returns>
    [Fact]
    public async Task LicensingFailsClosedWhenReadProjectionIsStale()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var stack = await keycloak.StackAsync(cancellationToken).ConfigureAwait(true);
        using var customer = new CommerceHttp(stack.CustomerGatewayAddress);
        using var admin = new CommerceHttp(stack.AdminGatewayAddress);
        var customerToken = (await keycloak.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true)).AccessToken;
        var staffToken = await keycloak.StaffTokenAsync(keycloak.StaffFull, cancellationToken).ConfigureAwait(true);
        var checkout = await CommerceFlow.ActivateAsync(
            stack,
            customer,
            admin,
            keycloak.CustomerA,
            customerToken,
            staffToken,
            "shared",
            [],
            cancellationToken).ConfigureAwait(true);
        var active = await CommerceFlow.CustomerOrderAsync(customer, customerToken, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        var document = active["license"]!["document"]!.GetValue<string>();
        var desired = await CommerceFlow.DesiredRevisionAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);

        await stack.StopOrdersAsync(cancellationToken).ConfigureAwait(true);
        try
        {
            await AssertStaleProjectionFailsClosedAsync(
                stack,
                checkout.OrderId,
                checkout.SubscriptionId,
                document,
                desired,
                cancellationToken).ConfigureAwait(true);
        }
        finally
        {
            await stack.RestartOrdersWithReadConnectionAsync(ordersReadConnection: null, cancellationToken).ConfigureAwait(true);
        }
    }

    /// <summary>The optional VerifyLicense echo is compared with the desired generation, never the signed revision.</summary>
    /// <returns>The desired-generation echo assertion task.</returns>
    [Fact]
    public async Task VerifyLicenseEchoComparesDesiredGenerationNotSignedRevision()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var stack = await keycloak.StackAsync(cancellationToken).ConfigureAwait(true);
        using var customer = new CommerceHttp(stack.CustomerGatewayAddress);
        using var admin = new CommerceHttp(stack.AdminGatewayAddress);
        var customerToken = (await keycloak.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true)).AccessToken;
        var staffToken = await keycloak.StaffTokenAsync(keycloak.StaffFull, cancellationToken).ConfigureAwait(true);
        var checkout = await CommerceFlow.ActivateAsync(
            stack,
            customer,
            admin,
            keycloak.CustomerA,
            customerToken,
            staffToken,
            "shared",
            [],
            cancellationToken).ConfigureAwait(true);
        var active = await CommerceFlow.CustomerOrderAsync(customer, customerToken, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        var document = active["license"]!["document"]!.GetValue<string>();
        var signedRevision = active["license"]!["revision"]!.GetValue<uint>();
        signedRevision.ShouldBeGreaterThan(0u);

        // Force a desired generation distinct from the signed license revision while keeping the
        // signed document and the durable grant mutually consistent.
        var desiredRevision = signedRevision + 1000;
        await ForceDesiredGenerationAsync(stack, checkout.OrderId, desiredRevision, cancellationToken).ConfigureAwait(true);
        await AssertDesiredEchoAsync(stack, checkout, document, signedRevision, desiredRevision, cancellationToken).ConfigureAwait(true);
    }

    private static async Task ForceDesiredGenerationAsync(
        CommerceStack stack,
        Guid orderId,
        uint desiredRevision,
        CancellationToken cancellationToken)
    {
        (await Db.ExecuteAsync(
            stack.Postgres.Orders.ConnectionString,
            "UPDATE orders.\"Orders\" SET \"DesiredRevision\" = $2, \"AppliedDesiredRevision\" = $2 WHERE \"Id\" = $1",
            cancellationToken,
            orderId,
            (long)desiredRevision).ConfigureAwait(true)).ShouldBe(1);
        (await Db.ExecuteAsync(
            stack.Postgres.Licensing.ConnectionString,
            "UPDATE licensing.license_generations SET desired_revision = $2 WHERE order_id = $1 AND is_deleted = false",
            cancellationToken,
            orderId,
            (long)desiredRevision).ConfigureAwait(true)).ShouldBe(1);
        (await Db.ExecuteAsync(
            stack.Postgres.Licensing.ConnectionString,
            "UPDATE licensing.license_grants SET desired_revision = $2 WHERE order_id = $1 AND is_deleted = false AND state = 'active'",
            cancellationToken,
            orderId,
            (long)desiredRevision).ConfigureAwait(true)).ShouldBeGreaterThanOrEqualTo(1);
    }

    private async Task AssertDesiredEchoAsync(
        CommerceStack stack,
        Checkout checkout,
        string document,
        uint signedRevision,
        uint desiredRevision,
        CancellationToken cancellationToken)
    {
        var current = await CommerceFlow.GetCurrentLicenseAsync(
            stack,
            keycloak.TenantOneId,
            checkout.OrderId,
            checkout.SubscriptionId,
            desiredRevision,
            cancellationToken).ConfigureAwait(true);
        current.License.Document.ShouldBe(document);
        current.License.Revision.ShouldBe(signedRevision);

        var token = await CommerceFlow.WorkloadTokenAsync(keycloak, cancellationToken).ConfigureAwait(true);
        using var channel = CommerceFlow.LicensingChannel(stack);
        var client = new LicenseV2.Licensing.LicensingClient(channel);
        var verify = new LicenseV2.VerifyLicenseRequest
        {
            Document = document,
            ExpectedTenantId = keycloak.TenantOneId.ToString("D"),
            ExpectedSubscriptionId = checkout.SubscriptionId.ToString("D"),
        };
        var valid = await client.VerifyLicenseAsync(
            verify,
            CommerceFlow.BindingHeaders(token, keycloak.TenantOneId, checkout.OrderId, checkout.SubscriptionId, desiredRevision),
            cancellationToken: cancellationToken).ConfigureAwait(true);
        valid.Valid.ShouldBeTrue();
        valid.Claims.Revision.ShouldBe(signedRevision);

        var staleEcho = await Should.ThrowAsync<RpcException>(async () => await client.VerifyLicenseAsync(
            verify,
            CommerceFlow.BindingHeaders(token, keycloak.TenantOneId, checkout.OrderId, checkout.SubscriptionId, signedRevision),
            cancellationToken: cancellationToken).ConfigureAwait(true)).ConfigureAwait(true);
        staleEcho.StatusCode.ShouldBe(StatusCode.InvalidArgument);
        staleEcho.Trailers.ShouldContain(entry => string.Equals(entry.Key, "teck-commerce-error-code", StringComparison.Ordinal)
            && string.Equals(entry.Value, "invalid_request", StringComparison.Ordinal));
    }

    private async Task AssertStaleProjectionFailsClosedAsync(
        CommerceStack stack,
        Guid orderId,
        Guid subscriptionId,
        string document,
        uint desired,
        CancellationToken cancellationToken)
    {
        var staleRead = await CloneOrdersDatabaseAsync(stack.Postgres, cancellationToken).ConfigureAwait(true);

        // The snapshot still matches the active generation; the authoritative row has moved on.
        _ = await Db.ScalarAsync(
            stack.Postgres.Orders.ConnectionString,
            "UPDATE orders.\"Orders\" SET \"DesiredRevision\" = \"DesiredRevision\" + 1 WHERE \"Id\" = $1 RETURNING \"DesiredRevision\"",
            cancellationToken,
            orderId).ConfigureAwait(true);

        await stack.RestartOrdersWithReadConnectionAsync(ordersReadConnection: staleRead, cancellationToken).ConfigureAwait(true);
        var licensingToken = await CommerceFlow.LicensingWorkloadTokenAsync(keycloak, cancellationToken).ConfigureAwait(true);
        bool? authoritative = null;
        await BoundedWait.UntilAsync(
            async token =>
            {
                try
                {
                    authoritative = await CommerceFlow.CheckEntitlementAsync(
                        stack,
                        licensingToken,
                        keycloak.CustomerA.TenantId,
                        orderId,
                        subscriptionId,
                        desired,
                        token).ConfigureAwait(false);
                    return true;
                }
                catch (RpcException exception) when (exception.StatusCode is StatusCode.Unavailable or StatusCode.Internal or StatusCode.Unknown)
                {
                    return false;
                }
            },
            TimeSpan.FromSeconds(60),
            "Orders did not serve the authoritative entitlement state after the stale-read restart.",
            cancellationToken).ConfigureAwait(true);
        (authoritative ?? true).ShouldBeFalse();

        var licenseReadToken = await CommerceFlow.WorkloadTokenAsync(keycloak, cancellationToken).ConfigureAwait(true);
        await AssertStaleLicenseRevokedAsync(
            stack,
            licenseReadToken,
            document,
            orderId,
            subscriptionId,
            desired,
            cancellationToken).ConfigureAwait(true);
    }

    private async Task AssertStaleLicenseRevokedAsync(
        CommerceStack stack,
        string licenseReadToken,
        string document,
        Guid orderId,
        Guid subscriptionId,
        uint desired,
        CancellationToken cancellationToken)
    {
        var current = await CommerceFlow.GetCurrentLicenseMissWithTokenAsync(
            stack,
            licenseReadToken,
            keycloak.CustomerA.TenantId,
            orderId,
            subscriptionId,
            desired,
            cancellationToken).ConfigureAwait(true);
        current.StatusCode.ShouldBe(StatusCode.NotFound);

        var verification = await CommerceFlow.VerifyWithTokenAsync(
            stack,
            licenseReadToken,
            document,
            keycloak.CustomerA.TenantId,
            subscriptionId,
            cancellationToken).ConfigureAwait(true);
        verification.Valid.ShouldBeFalse();
        verification.Rejection.ShouldBe(LicenseV2.RejectionCode.Revoked);
    }

    private static void AssertTokenClaims(string token, string clientId, string audience, params string[] roles)
    {
        var payload = TokenPayload(token);
        payload["azp"]!.GetValue<string>().ShouldBe(clientId);
        Audiences(payload).ShouldContain(audience, StringComparer.Ordinal);
        string[] granted = payload["resource_access"]?[audience]?["roles"] is JsonArray array
            ? [.. array.Select(role => role!.GetValue<string>())]
            : [];
        foreach (var role in roles)
        {
            granted.ShouldContain(role, StringComparer.Ordinal);
        }
    }

    private static JsonObject TokenPayload(string token)
    {
        var parts = token.Split('.');
        parts.Length.ShouldBe(3);
        var body = parts[1].Replace('-', '+').Replace('_', '/');
        body = body.PadRight(body.Length + ((4 - (body.Length % 4)) % 4), '=');
        return JsonNode.Parse(Convert.FromBase64String(body))!.AsObject();
    }

    private static string[] Audiences(JsonObject payload) => payload["aud"] switch
    {
        JsonArray array => [.. array.Select(value => value!.GetValue<string>())],
        JsonValue value => [value.GetValue<string>()],
        _ => [],
    };

    private static async Task<string> CloneOrdersDatabaseAsync(CommercePostgresFixture postgres, CancellationToken cancellationToken)
    {
        var database = "orders_stale_" + Guid.NewGuid().ToString("N");
        var admin = new NpgsqlConnectionStringBuilder(postgres.Orders.AdminConnectionString) { Database = "postgres" };
        await BoundedWait.UntilAsync(
            async token =>
            {
                try
                {
#pragma warning disable MA0004 // await using cannot take ConfigureAwait; disposal is already non-context-bound.
                    await using var connection = new NpgsqlConnection(admin.ConnectionString);
#pragma warning restore MA0004
                    await connection.OpenAsync(token).ConfigureAwait(false);
                    var terminate = connection.CreateCommand();
                    await using (terminate.ConfigureAwait(false))
                    {
                        terminate.CommandText = "SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = $1 AND pid <> pg_backend_pid()";
                        _ = terminate.Parameters.AddWithValue(postgres.Orders.Database);
                        _ = await terminate.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                    }

                    var command = connection.CreateCommand();
                    await using var commandLifetime = command.ConfigureAwait(false);
                    using var identifier = new NpgsqlCommandBuilder();
#pragma warning disable CA2100 // Both identifiers are quoted by NpgsqlCommandBuilder; values are fixture-controlled.
                    command.CommandText = "CREATE DATABASE " + identifier.QuoteIdentifier(database)
                        + " TEMPLATE " + identifier.QuoteIdentifier(postgres.Orders.Database);
#pragma warning restore CA2100
                    _ = await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                    return true;
                }
                catch (PostgresException exception) when (string.Equals(exception.SqlState, "55006", StringComparison.Ordinal))
                {
                    return false;
                }
            },
            TimeSpan.FromSeconds(30),
            "The orders-read snapshot database could not be cloned while the template was in use.",
            cancellationToken).ConfigureAwait(false);
        await Db.ResetAsync(postgres.Orders.ConnectionString).ConfigureAwait(false);

        return new NpgsqlConnectionStringBuilder(postgres.Orders.ConnectionString) { Database = database }.ConnectionString;
    }

    private static IEnumerable<(HttpMethod Method, string Path)> AdminOperations(Guid tenant, Guid orderId)
    {
        var prefix = "/v1/admin/commerce/tenants/" + tenant.ToString("D") + "/orders";
        yield return (HttpMethod.Get, prefix);
        yield return (HttpMethod.Get, prefix + "/" + orderId.ToString("D"));
        yield return (HttpMethod.Post, prefix + "/" + orderId.ToString("D") + "/decision");
        yield return (HttpMethod.Post, prefix + "/" + orderId.ToString("D") + "/placement-evidence");
        yield return (HttpMethod.Get, "/v1/admin/commerce/tenants/" + tenant.ToString("D") + "/catalog");
        yield return (HttpMethod.Get, "/v1/admin/commerce/organizations?name=Commerce");
        yield return (HttpMethod.Get, "/v1/admin/commerce/order-lookup/" + orderId.ToString("D"));
        yield return (HttpMethod.Get, "/v1/admin/commerce/tenants/" + tenant.ToString("D") + "/workspace");
        yield return (HttpMethod.Get, "/v1/admin/commerce/order-work-queue");
    }
#pragma warning restore SA1202, SA1204
}
