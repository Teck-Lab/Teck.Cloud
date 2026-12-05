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
            CommerceAuth.EntitlementCheckPermission,
            CommerceAuth.OrdersReadPermission);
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
        deniedEntitlement.StatusCode.ShouldBe(StatusCode.PermissionDenied);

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
        deniedLicense.StatusCode.ShouldBe(StatusCode.PermissionDenied);

        await AssertLicensingWorkloadCannotReadLicenseAsync(stack, tenant, cancellationToken).ConfigureAwait(true);
        await AssertDesignatedCallersAcceptedAsync(stack, tenant, cancellationToken).ConfigureAwait(true);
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
        string[] granted = payload["realm_access"]?["roles"] is JsonArray array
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
        NpgsqlConnection.ClearAllPools();
        Db.Reset();

        return new NpgsqlConnectionStringBuilder(postgres.Orders.ConnectionString) { Database = database }.ConnectionString;
    }
#pragma warning restore SA1202, SA1204
}
