using System.Net;
using Commerce.IntegrationTests.Infrastructure;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using Teck.Cloud.Commerce.Contracts;
using Wolverine;
using Xunit;
using LicenseV2 = Teck.Cloud.Commerce.Licensing.V2;
using LicensingHostApi = Teck.Cloud.Commerce.Licensing.Host.LicensingHost;
using OrdersV2 = Teck.Cloud.Commerce.Orders.V2;

namespace Commerce.IntegrationTests.Tests;

/// <summary>Durable desired-generation fencing and license revision semantics.</summary>
/// <param name="keycloak">The shared disposable identity provider.</param>
[Collection(CommerceIntegrationSuite.Name)]
public sealed class LicensingGenerationTests(CommerceKeycloakFixture keycloak)
{
    private const string MissingGenerationRowsSql =
        "SELECT count(*) FROM licensing.license_generations WHERE tenant_id = $1 AND order_id = $2";

    private const string MissingGrantRowsSql =
        "SELECT count(*) FROM licensing.license_grants WHERE tenant_id = $1 AND order_id = $2";

    /// <summary>Superseding the same binding makes the old generation an exact miss and one active grant.</summary>
    /// <returns>The generation assertion task.</returns>
    [Fact]
    public async Task SupersededGenerationIsScopedMissAndOneActiveGrantRemains()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var stack = await keycloak.StackAsync(cancellationToken).ConfigureAwait(true);
        var customerToken = (await keycloak.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true)).AccessToken;
        var staffToken = await keycloak.StaffTokenAsync(keycloak.StaffFull, cancellationToken).ConfigureAwait(true);
        using var customer = new CommerceHttp(stack.CustomerGatewayAddress);
        using var admin = new CommerceHttp(stack.AdminGatewayAddress);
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
        var generation = await CommerceFlow.DesiredRevisionAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        generation.ShouldBeGreaterThan(0u);
        var (firstDocument, _) = await ReadFirstGenerationAsync(stack, checkout, generation, cancellationToken).ConfigureAwait(true);
        var nextGeneration = await SupersedeGenerationAsync(stack, customer, admin, customerToken, staffToken, checkout, generation, cancellationToken).ConfigureAwait(true);
        await AssertRemainingActiveGrantAsync(stack, checkout, nextGeneration, firstDocument, cancellationToken).ConfigureAwait(true);
        var snapshot = await CaptureCurrentGrantSnapshotAsync(stack, checkout, nextGeneration, cancellationToken).ConfigureAwait(true);

        // (1) A valid disabled snapshot for the superseded desired revision is a fenced miss.
        await AssertFencedProbeKeepsCurrentGrantAsync(stack, checkout, generation, nextGeneration, snapshot, cancellationToken).ConfigureAwait(true);

        // (2) The same valid disabled snapshot for the current desired revision is also fenced.
        await AssertFencedProbeKeepsCurrentGrantAsync(stack, checkout, nextGeneration, nextGeneration, snapshot, cancellationToken).ConfigureAwait(true);
        await AssertWrongBindingIsScopedMissAsync(stack, checkout, nextGeneration, cancellationToken).ConfigureAwait(true);
    }

#pragma warning disable MA0051 // The ordered outage, clean, negative and contradictory replies read as acceptance proofs.
    /// <summary>Stopping Orders fails both licensing RPCs closed and the committed grant survives the restart.</summary>
    /// <returns>The outage assertion task.</returns>
    [Fact]
    public async Task OrdersOutageFailsBothLicensingRpcsClosed()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var stack = await keycloak.StackAsync(cancellationToken).ConfigureAwait(true);
        var customerToken = (await keycloak.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true)).AccessToken;
        var staffToken = await keycloak.StaffTokenAsync(keycloak.StaffFull, cancellationToken).ConfigureAwait(true);
        using var customer = new CommerceHttp(stack.CustomerGatewayAddress);
        using var admin = new CommerceHttp(stack.AdminGatewayAddress);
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
        var generation = await CommerceFlow.DesiredRevisionAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        generation.ShouldBeGreaterThan(0u);

        var workloadToken = await CommerceFlow.WorkloadTokenAsync(keycloak, cancellationToken).ConfigureAwait(true);
        using var channel = CommerceFlow.LicensingChannel(stack);
        var client = new LicenseV2.Licensing.LicensingClient(channel);
        var getRequest = new LicenseV2.GetCurrentLicenseRequest
        {
            TenantId = keycloak.CustomerA.TenantId.ToString("D"),
            OrderId = checkout.OrderId.ToString("D"),
            SubscriptionId = checkout.SubscriptionId.ToString("D"),
            DesiredRevision = generation,
        };
        var headers = CommerceFlow.BindingHeaders(workloadToken, keycloak.CustomerA.TenantId, checkout.OrderId, checkout.SubscriptionId, generation);
        var active = await client.GetCurrentLicenseAsync(getRequest, headers, cancellationToken: cancellationToken).ConfigureAwait(true);
        var document = active.License.Document;
        document.ShouldNotBeNullOrWhiteSpace();
        var revision = active.License.Revision;
        revision.ShouldBeGreaterThan(0u);
        var verifyRequest = new LicenseV2.VerifyLicenseRequest
        {
            Document = document,
            ExpectedTenantId = keycloak.CustomerA.TenantId.ToString("D"),
            ExpectedSubscriptionId = checkout.SubscriptionId.ToString("D"),
        };
        await AssertActiveGrantAsync(client, getRequest, verifyRequest, headers, document, revision, cancellationToken).ConfigureAwait(true);

        await stack.StopOrdersAsync(cancellationToken).ConfigureAwait(true);
        try
        {
            await AssertBothLicensingRpcsUnavailableAsync(client, getRequest, verifyRequest, headers, cancellationToken).ConfigureAwait(true);
        }
        finally
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromMinutes(3));
            await stack.StartOrdersAsync(cleanup.Token).ConfigureAwait(true);
        }

        await WaitOrdersEntitlementReadyAsync(
            client,
            getRequest,
            headers,
            document,
            "Orders did not resume serving licensing entitlement checks after restart.",
            cancellationToken).ConfigureAwait(true);
        await AssertActiveGrantAsync(client, getRequest, verifyRequest, headers, document, revision, cancellationToken).ConfigureAwait(true);
    }

    /// <summary>A trailered OK Orders reply cannot satisfy either licensing RPC.</summary>
    /// <returns>The contradictory-success assertion task.</returns>
    [Fact]
    public async Task ContradictoryOrdersSuccessFailsBothLicensingRpcsClosed()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var stack = await keycloak.StackAsync(cancellationToken).ConfigureAwait(true);
        var customerToken = (await keycloak.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true)).AccessToken;
        var staffToken = await keycloak.StaffTokenAsync(keycloak.StaffFull, cancellationToken).ConfigureAwait(true);
        using var customer = new CommerceHttp(stack.CustomerGatewayAddress);
        using var admin = new CommerceHttp(stack.AdminGatewayAddress);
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
        var generation = await CommerceFlow.DesiredRevisionAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        generation.ShouldBeGreaterThan(0u);

        var workloadToken = await CommerceFlow.WorkloadTokenAsync(keycloak, cancellationToken).ConfigureAwait(true);
        using var channel = CommerceFlow.LicensingChannel(stack);
        var client = new LicenseV2.Licensing.LicensingClient(channel);
        var getRequest = new LicenseV2.GetCurrentLicenseRequest
        {
            TenantId = keycloak.CustomerA.TenantId.ToString("D"),
            OrderId = checkout.OrderId.ToString("D"),
            SubscriptionId = checkout.SubscriptionId.ToString("D"),
            DesiredRevision = generation,
        };
        var headers = CommerceFlow.BindingHeaders(workloadToken, keycloak.CustomerA.TenantId, checkout.OrderId, checkout.SubscriptionId, generation);
        var active = await client.GetCurrentLicenseAsync(getRequest, headers, cancellationToken: cancellationToken).ConfigureAwait(true);
        var document = active.License.Document;
        document.ShouldNotBeNullOrWhiteSpace();
        var revision = active.License.Revision;
        revision.ShouldBeGreaterThan(0u);
        var verifyRequest = new LicenseV2.VerifyLicenseRequest
        {
            Document = document,
            ExpectedTenantId = keycloak.CustomerA.TenantId.ToString("D"),
            ExpectedSubscriptionId = checkout.SubscriptionId.ToString("D"),
        };
        await AssertActiveGrantAsync(client, getRequest, verifyRequest, headers, document, revision, cancellationToken).ConfigureAwait(true);

        await stack.StopOrdersAsync(cancellationToken).ConfigureAwait(true);
        try
        {
            await using var orders = await ScriptedOrdersServer.StartAsync(stack.OrdersBind, cancellationToken).ConfigureAwait(true);

            // Clean replies prove the scripted upstream is reachable and that the real Licensing
            // handlers still project both legitimate positive and negative outcomes.
            orders.Respond(eligible: true, errorTrailer: null);
            await WaitOrdersEntitlementReadyAsync(
                client,
                getRequest,
                headers,
                document,
                "The scripted Orders listener did not serve a canonical eligibility reply.",
                cancellationToken).ConfigureAwait(true);
            await AssertActiveGrantAsync(client, getRequest, verifyRequest, headers, document, revision, cancellationToken).ConfigureAwait(true);

            orders.Respond(eligible: false, errorTrailer: null);
            await AssertNotEntitledAsync(client, getRequest, verifyRequest, headers, cancellationToken).ConfigureAwait(true);

            // The protobuf payload remains otherwise positive; only the OK-plus-code metadata is
            // contradictory. Both RPCs must fail closed and the scripted listener must have served
            // each attempt, so the assertion cannot pass on a transport failure.
            orders.Respond(eligible: true, errorTrailer: CommerceErrorCodes.Forbidden);
            var checksBefore = orders.Checks;
            await AssertBothLicensingRpcsUnavailableAsync(client, getRequest, verifyRequest, headers, cancellationToken).ConfigureAwait(true);
            orders.Checks.ShouldBe(checksBefore + 2, "the contradictory Orders replies must have reached the licensing handlers");
        }
        finally
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromMinutes(3));
            await stack.StartOrdersAsync(cleanup.Token).ConfigureAwait(true);
        }

        await WaitOrdersEntitlementReadyAsync(
            client,
            getRequest,
            headers,
            document,
            "Orders did not resume serving licensing entitlement checks after restart.",
            cancellationToken).ConfigureAwait(true);
        await AssertActiveGrantAsync(client, getRequest, verifyRequest, headers, document, revision, cancellationToken).ConfigureAwait(true);
    }
#pragma warning restore MA0051

    /// <summary>The Orders workload hop rejects cleartext under the independent Commerce HTTPS transport.</summary>
    [Fact]
    public void LicensingOutboundCredentialsRejectCleartextUnderHttpsCommerceTransport()
    {
        // The identity transport remains the fixture's cleartext loopback profile. Only the independent
        // Commerce selector can authorize the Orders hop, so this fails before credentials are composed.
        var failure = Should.Throw<InvalidOperationException>(() => LicensingHostApi.Build(
            LicensingGuardArguments(
                transport: "Https",
                listenUrl: "https://127.0.0.1:15081",
                cleartext: false,
                ordersAddress: "http://127.0.0.1:15080")));

        failure.Message.ShouldContain("CommerceOrders:GrpcAddress", Case.Sensitive);
    }

    /// <summary>The Commerce transport selector is validated without consulting the identity transport.</summary>
    /// <param name="environment">Host environment under test.</param>
    /// <param name="transport">Configured Commerce transport.</param>
    [Theory]
    [InlineData("Staging", "IsolatedDevelopment")]
    [InlineData("Testing", "Cleartext")]
    public void LicensingCommerceTransportIsValidated(string environment, string transport)
    {
        _ = Should.Throw<InvalidOperationException>(() => LicensingHostApi.Build(
            LicensingGuardArguments(environment: environment, transport: transport)));
    }

    /// <summary>A cleartext Licensing listener exists only in the explicit isolated loopback profile.</summary>
    /// <param name="listenUrl">Configured gRPC listener, or null to exercise the fallback listener.</param>
    /// <param name="cleartext">Whether the cleartext HTTP/2 flag is set.</param>
    [Theory]
    [InlineData("http://0.0.0.0:15081", true)]
    [InlineData("http://127.0.0.2:15081", true)]
    [InlineData("http://127.1:15081", true)]
    [InlineData("http://127.0.0.1:0", true)]
    [InlineData("http://localhost:15081", true)]
    [InlineData("http://127.0.0.1", true)]
    [InlineData("https://127.0.0.1:15081", true)]
    [InlineData("http://127.0.0.1:15081", false)]
    [InlineData(null, true)]
    public void LicensingCleartextListenerRequiresExplicitLoopbackProfile(string? listenUrl, bool cleartext)
    {
        _ = Should.Throw<InvalidOperationException>(() => LicensingHostApi.Build(
            LicensingGuardArguments(listenUrl: listenUrl, cleartext: cleartext)));
    }

    /// <summary>The isolated literal-loopback Commerce profile composes without a listener error.</summary>
    /// <returns>The composition assertion task.</returns>
    [Fact]
    public async Task LicensingHostComposesIndependentLoopbackCommerceProfile()
    {
        await using var application = LicensingHostApi.Build(LicensingGuardArguments());
        _ = application.Services.GetRequiredService<CommerceAuthOptions>().ShouldNotBeNull();
    }

    /// <summary>An explicitly configured private socket cannot be combined with alternate endpoints.</summary>
    /// <param name="argument">The competing Kestrel setting.</param>
    [Theory]
    [InlineData("--Kestrel:Endpoints:Alternate:Url=https://127.0.0.1:15082")]
    [InlineData("--preferHostingUrls=true")]
    public void LicensingRejectsCompetingPrivateListenerConfiguration(string argument)
    {
        var failure = Should.Throw<InvalidOperationException>(() => LicensingHostApi.Build([.. LicensingGuardArguments(), argument]));
        failure.Message.ShouldContain("CommerceLicensing:Grpc:ListenUrl", Case.Sensitive);
    }

    /// <summary>Only the private listener serves Licensing, even when forwarding is enabled.</summary>
    /// <returns>The listener-publication assertion task.</returns>
    [Fact]
    public async Task LicensingDocumentIsNotPublishedWithoutConfiguredPrivateListener()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var stack = await CommerceStack.StartAsync(keycloak, cancellationToken).ConfigureAwait(true);
        await using var stackLifetime = stack.ConfigureAwait(true);
        var application = LicensingHostApi.Build(LicensingFallbackArguments(stack));
        try
        {
            await application.StartAsync(cancellationToken).ConfigureAwait(true);
            var address = BoundAddress(application);
            using var client = new HttpClient { BaseAddress = address };
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("/openapi/licensing-v1.json", UriKind.Relative))
            {
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using var response = await client.SendAsync(request, cancellationToken).ConfigureAwait(true);

            response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
            (await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(true)).ShouldBeEmpty();

            using var fallbackChannel = GrpcChannel.ForAddress(address);
            await AssertLicensingRpcAdmissionAsync(fallbackChannel, StatusCode.Unimplemented, headers: null, cancellationToken).ConfigureAwait(true);
            await AssertForwardedPrivateListenerAsync(stack, cancellationToken).ConfigureAwait(true);
        }
        finally
        {
            await application.StopAsync(CancellationToken.None).ConfigureAwait(true);
            await application.DisposeAsync().ConfigureAwait(true);
        }
    }

    private static async Task AssertForwardedPrivateListenerAsync(CommerceStack stack, CancellationToken cancellationToken)
    {
        await stack.Licensing.RestartAsync(
            [.. LicensingListenerArguments(stack), "--ForwardedHeaders_Enabled=true"],
            cancellationToken).ConfigureAwait(true);
        var options = stack.Licensing.Application.Services.GetRequiredService<IOptions<ForwardedHeadersOptions>>().Value;
        (options.ForwardedHeaders & ForwardedHeaders.XForwardedFor).ShouldBe(ForwardedHeaders.XForwardedFor);

        using var channel = CommerceFlow.LicensingChannel(stack);
        var headers = new Metadata { { "x-forwarded-for", "192.0.2.1" } };
        await AssertLicensingRpcAdmissionAsync(channel, StatusCode.Unauthenticated, headers, cancellationToken).ConfigureAwait(true);
    }

    private static async Task AssertLicensingRpcAdmissionAsync(
        GrpcChannel channel,
        StatusCode expected,
        Metadata? headers,
        CancellationToken cancellationToken)
    {
        var client = new LicenseV2.Licensing.LicensingClient(channel);
        var read = await Should.ThrowAsync<RpcException>(() => client.GetCurrentLicenseAsync(
            new LicenseV2.GetCurrentLicenseRequest(), headers, cancellationToken: cancellationToken).ResponseAsync).ConfigureAwait(true);
        read.StatusCode.ShouldBe(expected);
        var verify = await Should.ThrowAsync<RpcException>(() => client.VerifyLicenseAsync(
            new LicenseV2.VerifyLicenseRequest(), headers, cancellationToken: cancellationToken).ResponseAsync).ConfigureAwait(true);
        verify.StatusCode.ShouldBe(expected);
    }

    private static string[] LicensingListenerArguments(CommerceStack stack) => CommerceTestConfiguration.Licensing(
        stack.Keycloak,
        stack.Postgres,
        stack.Rabbit,
        stack.Redis,
        stack.LicensingAddress,
        stack.OrdersAddress,
        "K1",
        stack.KeyRing.Initial());

    private static string[] LicensingFallbackArguments(CommerceStack stack)
    {
        var arguments = LicensingListenerArguments(stack)
            .Where(static argument => !argument.StartsWith("--CommerceLicensing:Grpc:ListenUrl=", StringComparison.Ordinal)
                && !argument.StartsWith("--CommerceLicensing:Grpc:CleartextHttp2=", StringComparison.Ordinal))
            .Append("--Kestrel:Endpoints:Fallback:Url=http://127.0.0.1:0")
            .Append("--Kestrel:Endpoints:Fallback:Protocols=Http2");
        return [.. arguments];
    }

    private static string[] LicensingGuardArguments(
        string environment = "Testing",
        string transport = "IsolatedDevelopment",
        string? listenUrl = "http://127.0.0.1:15081",
        bool cleartext = true,
        string ordersAddress = "http://127.0.0.1:15080")
    {
        var arguments = new List<string>
        {
            "--environment=" + environment,
            "--Commerce:Transport=" + transport,
            "--ConnectionStrings:LicensingWrite=Host=127.0.0.1;Port=1;Database=licensing;Username=licensing;Password=licensing",
            "--ConnectionStrings:LicensingRead=Host=127.0.0.1;Port=1;Database=licensing;Username=licensing;Password=licensing",
            "--ConnectionStrings:rabbitmq=amqp://guest:guest@127.0.0.1:1/",
            "--ConnectionStrings:redis=127.0.0.1:1",
            "--CommerceLicensing:Redis:Standalone=true",
            "--CommerceLicensing:ActiveKeyId=K1",
            "--CommerceLicensing:Database:AutoMigrate=false",
            "--CommerceOrders:GrpcAddress=" + ordersAddress,
            "--Commerce:Identity:ServerUrl=http://127.0.0.1:1",
            "--Commerce:Identity:Realm=teck-local",
            "--Commerce:Identity:PublicIssuer=http://127.0.0.1:1/realms/teck-local",
            "--Commerce:Identity:Transport=IsolatedDevelopment",
            "--Commerce:Identity:TokenEndpoint=http://127.0.0.1:1/realms/teck-local/protocol/openid-connect/token",
            "--Commerce:Identity:ClientId=" + CommerceAuth.LicensingWorkloadClientId,
            "--Commerce:Identity:ClientSecret=focused-licensing-guard-secret",
            "--Commerce:Identity:InternalClientIds:0=" + CommerceAuth.OrdersWorkloadClientId,
            "--Commerce:Identity:TenantReaderSecret=focused-tenant-reader-secret",
        };
        if (listenUrl is not null)
        {
            arguments.Add("--CommerceLicensing:Grpc:ListenUrl=" + listenUrl);
        }

        if (cleartext)
        {
            arguments.Add("--CommerceLicensing:Grpc:CleartextHttp2=true");
        }

        foreach (var (key, value) in new CommerceKeyRing().Initial())
        {
            arguments.Add("--" + key + "=" + value);
        }

        return [.. arguments];
    }

    private static Uri BoundAddress(Microsoft.AspNetCore.Builder.WebApplication application)
    {
        var address = application.Services.GetRequiredService<IServer>().Features
            .Get<IServerAddressesFeature>()?.Addresses.SingleOrDefault();
        return Uri.TryCreate(address, UriKind.Absolute, out var bound)
            ? bound
            : throw new InvalidOperationException("The Licensing host did not bind a listener.");
    }

    private static Task<long> MissingBindingRowsAsync(
        CommerceStack stack,
        string sql,
        Guid tenantId,
        Guid orderId,
        CancellationToken cancellationToken) =>
        Db.ScalarAsync(
            stack.Postgres.Licensing.ConnectionString,
            sql,
            cancellationToken,
            tenantId.ToString("D"),
            orderId);

    private static async Task<string[]> GrantStatesAsync(CommerceStack stack, Guid orderId, CancellationToken cancellationToken)
    {
        var connection = new Npgsql.NpgsqlConnection(stack.Postgres.Licensing.ConnectionString);
        await using var connectionLifetime = connection.ConfigureAwait(false);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(true);
        var command = connection.CreateCommand();
        await using (command.ConfigureAwait(false))
        {
            command.CommandText = "SELECT state FROM licensing.license_grants WHERE order_id = $1 AND is_deleted = false ORDER BY desired_revision";
            _ = command.Parameters.AddWithValue(orderId);
            var states = new List<string>();
            var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(true);
            await using (reader.ConfigureAwait(false))
            {
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(true))
                {
                    states.Add(reader.GetString(0));
                }

                return [.. states];
            }
        }
    }

    private static async Task AssertActiveGrantAsync(
        LicenseV2.Licensing.LicensingClient client,
        LicenseV2.GetCurrentLicenseRequest getRequest,
        LicenseV2.VerifyLicenseRequest verifyRequest,
        Metadata headers,
        string document,
        uint revision,
        CancellationToken cancellationToken)
    {
        var current = await client.GetCurrentLicenseAsync(getRequest, headers, cancellationToken: cancellationToken).ConfigureAwait(false);
        current.License.Document.ShouldBe(document);
        current.License.Revision.ShouldBe(revision);
        var verified = await client.VerifyLicenseAsync(verifyRequest, headers, cancellationToken: cancellationToken).ConfigureAwait(false);
        verified.Valid.ShouldBeTrue();
        var effective = verified.Claims.ShouldNotBeNull();
        effective.TenantId.ShouldBe(getRequest.TenantId);
        effective.OrderId.ShouldBe(getRequest.OrderId);
        effective.SubscriptionId.ShouldBe(getRequest.SubscriptionId);
        effective.Revision.ShouldBe(revision);
        effective.KeyId.ShouldNotBeNullOrWhiteSpace();
    }

    private static async Task AssertBothLicensingRpcsUnavailableAsync(
        LicenseV2.Licensing.LicensingClient client,
        LicenseV2.GetCurrentLicenseRequest getRequest,
        LicenseV2.VerifyLicenseRequest verifyRequest,
        Metadata headers,
        CancellationToken cancellationToken)
    {
        var getFailure = await Should.ThrowAsync<RpcException>(
            async () => await client.GetCurrentLicenseAsync(getRequest, headers, cancellationToken: cancellationToken).ConfigureAwait(false)).ConfigureAwait(false);
        AssertDependencyUnavailable(getFailure);
        var verifyFailure = await Should.ThrowAsync<RpcException>(
            async () => await client.VerifyLicenseAsync(verifyRequest, headers, cancellationToken: cancellationToken).ConfigureAwait(false)).ConfigureAwait(false);
        AssertDependencyUnavailable(verifyFailure);
    }

    private static void AssertDependencyUnavailable(RpcException failure)
    {
        failure.StatusCode.ShouldBe(StatusCode.Unavailable);
        var trailers = failure.Trailers.Where(entry => !entry.IsBinary).ToArray();
        trailers.Length.ShouldBe(1, "the unavailable response must carry exactly one nonbinary trailer");
        trailers[0].Key.ShouldBe(CommerceRpc.ErrorTrailer);
        trailers[0].Value.ShouldBe(CommerceErrorCodes.DependencyUnavailable);
    }

    private static async Task AssertNotEntitledAsync(
        LicenseV2.Licensing.LicensingClient client,
        LicenseV2.GetCurrentLicenseRequest getRequest,
        LicenseV2.VerifyLicenseRequest verifyRequest,
        Metadata headers,
        CancellationToken cancellationToken)
    {
        var miss = await Should.ThrowAsync<RpcException>(
            async () => await client.GetCurrentLicenseAsync(getRequest, headers, cancellationToken: cancellationToken).ConfigureAwait(false)).ConfigureAwait(false);
        miss.StatusCode.ShouldBe(StatusCode.NotFound);
        var trailers = miss.Trailers.Where(entry => string.Equals(entry.Key, CommerceRpc.ErrorTrailer, StringComparison.Ordinal)).ToArray();
        trailers.Length.ShouldBe(1);
        trailers[0].Value.ShouldBe(CommerceErrorCodes.NotFound);
        var verified = await client.VerifyLicenseAsync(verifyRequest, headers, cancellationToken: cancellationToken).ConfigureAwait(false);
        verified.Valid.ShouldBeFalse();
        verified.Rejection.ShouldBe(LicenseV2.RejectionCode.Revoked);
    }

    private static Task WaitOrdersEntitlementReadyAsync(
        LicenseV2.Licensing.LicensingClient client,
        LicenseV2.GetCurrentLicenseRequest getRequest,
        Metadata headers,
        string document,
        string because,
        CancellationToken cancellationToken) =>
        BoundedWait.UntilAsync(
            async token =>
            {
                try
                {
                    var current = await client.GetCurrentLicenseAsync(getRequest, headers, cancellationToken: token).ConfigureAwait(false);
                    return string.Equals(current.License.Document, document, StringComparison.Ordinal);
                }
                catch (RpcException failure) when (failure.StatusCode == StatusCode.Unavailable)
                {
                    return false;
                }
            },
            TimeSpan.FromMinutes(2),
            because,
            cancellationToken);

    private async Task<(string Document, uint Revision)> ReadFirstGenerationAsync(
        CommerceStack stack,
        Checkout checkout,
        uint generation,
        CancellationToken cancellationToken)
    {
        var first = await CommerceFlow.GetCurrentLicenseAsync(
            stack,
            keycloak.CustomerA.TenantId,
            checkout.OrderId,
            checkout.SubscriptionId,
            generation,
            cancellationToken).ConfigureAwait(true);
        first.License.Document.ShouldNotBeNullOrWhiteSpace();
        var firstRevision = first.License.Revision;
        firstRevision.ShouldBeGreaterThan(0u);
        return (first.License.Document, firstRevision);
    }

    private async Task<uint> SupersedeGenerationAsync(
        CommerceStack stack,
        CommerceHttp customer,
        CommerceHttp admin,
        string customerToken,
        string staffToken,
        Checkout checkout,
        uint generation,
        CancellationToken cancellationToken)
    {
        _ = await CommerceFlow.RecordEvidenceAsync(
            stack,
            admin,
            staffToken,
            keycloak.CustomerA.TenantId,
            checkout.OrderId,
            checkout.SubscriptionId,
            "shared",
            "generation-two-evidence-" + Guid.NewGuid().ToString("N"),
            cancellationToken).ConfigureAwait(true);
        await stack.RestartOrdersAsync(cancellationToken).ConfigureAwait(true);
        _ = await CommerceFlow.WaitActiveAsync(
            stack,
            customer,
            admin,
            customerToken,
            staffToken,
            keycloak.CustomerA.TenantId,
            checkout.OrderId,
            cancellationToken).ConfigureAwait(true);
        var nextGeneration = await CommerceFlow.DesiredRevisionAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        nextGeneration.ShouldBeGreaterThan(generation);

        var miss = await CommerceFlow.GetCurrentLicenseMissAsync(
            stack,
            keycloak.CustomerA.TenantId,
            checkout.OrderId,
            checkout.SubscriptionId,
            generation,
            cancellationToken).ConfigureAwait(true);
        miss.StatusCode.ShouldBe(StatusCode.NotFound);
        var trailers = miss.Trailers.Where(entry => string.Equals(entry.Key, "teck-commerce-error-code", StringComparison.Ordinal)).ToArray();
        trailers.Length.ShouldBe(1);
        trailers[0].Value.ShouldBe("not_found");
        return nextGeneration;
    }

    private async Task AssertRemainingActiveGrantAsync(
        CommerceStack stack,
        Checkout checkout,
        uint nextGeneration,
        string firstDocument,
        CancellationToken cancellationToken)
    {
        var current = await CommerceFlow.GetCurrentLicenseAsync(
            stack,
            keycloak.CustomerA.TenantId,
            checkout.OrderId,
            checkout.SubscriptionId,
            nextGeneration,
            cancellationToken).ConfigureAwait(true);
        current.License.Document.ShouldNotBeNullOrWhiteSpace();
        var activeRevision = await Db.ScalarAsync(
            stack.Postgres.Licensing.ConnectionString,
            "SELECT license_revision FROM licensing.license_grants WHERE order_id = $1 AND state = 'active' AND is_deleted = false",
            cancellationToken,
            checkout.OrderId).ConfigureAwait(true);
        current.License.Revision.ShouldBe(checked((uint)activeRevision));
        current.License.Revision.ShouldNotBe(nextGeneration);

        var verified = await CommerceFlow.VerifyAsync(stack, current.License.Document, keycloak.CustomerA.TenantId, checkout.SubscriptionId, cancellationToken).ConfigureAwait(true);
        verified.Valid.ShouldBeTrue();
        verified.Claims.Revision.ShouldBe(current.License.Revision);
        verified.Claims.Tier.ToString().ShouldBe("Shared");

        var states = await GrantStatesAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        states.ShouldContain("superseded", StringComparer.Ordinal);
        states.Count(state => string.Equals(state, "active", StringComparison.Ordinal)).ShouldBe(1);
        (await Db.ScalarAsync(
            stack.Postgres.Licensing.ConnectionString,
            "SELECT count(*) FROM licensing.license_grants WHERE order_id = $1 AND desired_revision = $2 AND state = 'active'",
            cancellationToken,
            checkout.OrderId,
            (long)nextGeneration).ConfigureAwait(true)).ShouldBe(1);

        var oldVerification = await CommerceFlow.VerifyAsync(stack, firstDocument, keycloak.CustomerA.TenantId, checkout.SubscriptionId, cancellationToken).ConfigureAwait(true);
        oldVerification.Valid.ShouldBeFalse();
        oldVerification.Rejection.ShouldBe(LicenseV2.RejectionCode.Revoked);
    }

    private async Task AssertWrongBindingIsScopedMissAsync(
        CommerceStack stack,
        Checkout checkout,
        uint nextGeneration,
        CancellationToken cancellationToken)
    {
        var missingOrderId = Guid.NewGuid();
        var tenantId = keycloak.CustomerA.TenantId;
        var missingGenerationRowsBefore = await MissingBindingRowsAsync(
            stack,
            MissingGenerationRowsSql,
            tenantId,
            missingOrderId,
            cancellationToken).ConfigureAwait(true);
        var missingGrantRowsBefore = await MissingBindingRowsAsync(
            stack,
            MissingGrantRowsSql,
            tenantId,
            missingOrderId,
            cancellationToken).ConfigureAwait(true);
        var readsBefore = stack.LicensingStoreReads.Sequence;
        var wrongBinding = await CommerceFlow.GetCurrentLicenseMissAsync(
            stack,
            keycloak.CustomerA.TenantId,
            missingOrderId,
            checkout.SubscriptionId,
            nextGeneration,
            cancellationToken).ConfigureAwait(true);
        wrongBinding.StatusCode.ShouldBe(StatusCode.NotFound);
        wrongBinding.Trailers.Count(entry => string.Equals(entry.Key, "teck-commerce-error-code", StringComparison.Ordinal)).ShouldBe(1);
        wrongBinding.Trailers.Single(entry => string.Equals(entry.Key, "teck-commerce-error-code", StringComparison.Ordinal)).Value.ShouldBe("not_found");

        // The sequence window is opened immediately before the awaited RPC and commands are attributed
        // by the missing order identifier, so this proves the missing-binding lookup itself read the
        // generation store. It is not a trace-level attribution: a concurrent background worker that
        // read the same unique missing order in this window would be indistinguishable.
        stack.LicensingStoreReads
            .CorrelatedReads(readsBefore, missingOrderId, CommerceStoreReadObserver.LicenseGenerationsTable)
            .ShouldNotBeEmpty("The same-tenant missing-binding request returned NOT_FOUND without reading the licensing generation store for that order.");
        (await MissingBindingRowsAsync(stack, MissingGenerationRowsSql, tenantId, missingOrderId, cancellationToken).ConfigureAwait(true))
            .ShouldBe(missingGenerationRowsBefore);
        (await MissingBindingRowsAsync(stack, MissingGrantRowsSql, tenantId, missingOrderId, cancellationToken).ConfigureAwait(true))
            .ShouldBe(missingGrantRowsBefore);

        var wrongTenantToken = await CommerceFlow.WorkloadTokenAsync(keycloak, cancellationToken).ConfigureAwait(true);
        using var channel = CommerceFlow.LicensingChannel(stack);
        var client = new LicenseV2.Licensing.LicensingClient(channel);
        var denied = await Should.ThrowAsync<RpcException>(async () => await client.GetCurrentLicenseAsync(
            new LicenseV2.GetCurrentLicenseRequest
            {
                TenantId = keycloak.CustomerA.TenantId.ToString("D"),
                OrderId = checkout.OrderId.ToString("D"),
                SubscriptionId = checkout.SubscriptionId.ToString("D"),
                DesiredRevision = nextGeneration,
            },
            CommerceFlow.BindingHeaders(wrongTenantToken, keycloak.CustomerC.TenantId, checkout.OrderId, checkout.SubscriptionId, nextGeneration),
            cancellationToken: cancellationToken).ConfigureAwait(true)).ConfigureAwait(true);
        denied.StatusCode.ShouldBe(StatusCode.InvalidArgument);
        denied.Trailers.ShouldContain(entry => string.Equals(entry.Key, "teck-commerce-error-code", StringComparison.Ordinal) && string.Equals(entry.Value, "invalid_request", StringComparison.Ordinal));
    }

    private async Task<CurrentGrantSnapshot> CaptureCurrentGrantSnapshotAsync(
        CommerceStack stack,
        Checkout checkout,
        uint nextGeneration,
        CancellationToken cancellationToken)
    {
        var current = await CommerceFlow.GetCurrentLicenseAsync(
            stack,
            keycloak.CustomerA.TenantId,
            checkout.OrderId,
            checkout.SubscriptionId,
            nextGeneration,
            cancellationToken).ConfigureAwait(true);
        current.License.Document.ShouldNotBeNullOrWhiteSpace();
        current.License.Revision.ShouldBeGreaterThan(0u);
        var totalGrants = await Db.ScalarAsync(
            stack.Postgres.Licensing.ConnectionString,
            "SELECT count(*) FROM licensing.license_grants WHERE order_id = $1 AND is_deleted = false",
            cancellationToken,
            checkout.OrderId).ConfigureAwait(true);
        (await Db.ScalarAsync(
            stack.Postgres.Licensing.ConnectionString,
            "SELECT count(*) FROM licensing.license_grants WHERE order_id = $1 AND state = 'active' AND is_deleted = false",
            cancellationToken,
            checkout.OrderId).ConfigureAwait(true)).ShouldBe(1);
        return new CurrentGrantSnapshot(current.License.Document, current.License.Revision, totalGrants);
    }

    private async Task AssertFencedProbeKeepsCurrentGrantAsync(
        CommerceStack stack,
        Checkout checkout,
        uint probeRevision,
        uint nextGeneration,
        CurrentGrantSnapshot snapshot,
        CancellationToken cancellationToken)
    {
        // Await the real Licensing host's in-process handler through the tenant-scoped bus. This is
        // deliberately not a RabbitMQ transport delivery or a broker-deduplication check; a fresh
        // message identity keeps the probe independent of the generation's original event.
        var probe = new LicenseDesiredEvent(
            Guid.NewGuid(),
            DateTimeOffset.UtcNow,
            keycloak.CustomerA.TenantId,
            checkout.OrderId,
            checkout.SubscriptionId,
            probeRevision,
            Enabled: false,
            CommerceMessaging.SharedTier,
            [],
            NotAfter: null);
        var scope = stack.Licensing.Application.Services.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            var bus = scope.ServiceProvider.GetRequiredService<IMessageBus>();
            await bus.InvokeForTenantAsync(
                keycloak.CustomerA.TenantId.ToString("D"),
                probe,
                cancellationToken).ConfigureAwait(false);
        }

        await AssertUnchangedGrantAsync(stack, checkout, nextGeneration, snapshot, cancellationToken).ConfigureAwait(true);
    }

    private async Task AssertUnchangedGrantAsync(
        CommerceStack stack,
        Checkout checkout,
        uint nextGeneration,
        CurrentGrantSnapshot snapshot,
        CancellationToken cancellationToken)
    {
        // An admitted disabled snapshot would supersede the active grant and add an inactive one,
        // so the committed rows are read immediately as the observable wrong-outcome guard.
        (await Db.ScalarAsync(
            stack.Postgres.Licensing.ConnectionString,
            "SELECT count(*) FROM licensing.license_grants WHERE order_id = $1 AND is_deleted = false",
            cancellationToken,
            checkout.OrderId).ConfigureAwait(true)).ShouldBe(snapshot.TotalGrants);
        (await Db.ScalarAsync(
            stack.Postgres.Licensing.ConnectionString,
            "SELECT count(*) FROM licensing.license_grants WHERE order_id = $1 AND state = 'active' AND is_deleted = false",
            cancellationToken,
            checkout.OrderId).ConfigureAwait(true)).ShouldBe(1);
        (await Db.ScalarAsync(
            stack.Postgres.Licensing.ConnectionString,
            "SELECT license_revision FROM licensing.license_grants WHERE order_id = $1 AND state = 'active' AND is_deleted = false",
            cancellationToken,
            checkout.OrderId).ConfigureAwait(true)).ShouldBe(snapshot.Revision);
        (await Db.ScalarAsync(
            stack.Postgres.Licensing.ConnectionString,
            "SELECT count(*) FROM licensing.license_grants WHERE order_id = $1 AND desired_revision = $2 AND state = 'active'",
            cancellationToken,
            checkout.OrderId,
            (long)nextGeneration).ConfigureAwait(true)).ShouldBe(1);

        var current = await CommerceFlow.GetCurrentLicenseAsync(
            stack,
            keycloak.CustomerA.TenantId,
            checkout.OrderId,
            checkout.SubscriptionId,
            nextGeneration,
            cancellationToken).ConfigureAwait(true);
        current.License.Document.ShouldBe(snapshot.Document);
        current.License.Revision.ShouldBe(snapshot.Revision);
        var verified = await CommerceFlow.VerifyAsync(
            stack,
            snapshot.Document,
            keycloak.CustomerA.TenantId,
            checkout.SubscriptionId,
            cancellationToken).ConfigureAwait(true);
        verified.Valid.ShouldBeTrue();
        verified.Claims.Revision.ShouldBe(snapshot.Revision);
    }

    /// <summary>Scripts Orders v2 replies on the address the real Orders host normally owns.</summary>
    /// <remarks>
    /// This fixture replaces the upstream Orders process only to script wire-level replies. It does
    /// not emulate or replace the production authorization boundary, which remains covered by the
    /// private RPC denial suites.
    /// </remarks>
    private sealed class ScriptedOrdersServer : IAsyncDisposable
    {
        private readonly WebApplication _application;
        private readonly ScriptedOrdersState _state;

        private ScriptedOrdersServer(WebApplication application, ScriptedOrdersState state)
        {
            _application = application;
            _state = state;
        }

        internal int Checks => _state.Checks;

        /// <inheritdoc/>
        public async ValueTask DisposeAsync() =>
            await CommerceFixtureCleanup.StopAndDisposeAsync(_application, CancellationToken.None).ConfigureAwait(false);

        internal static async Task<ScriptedOrdersServer> StartAsync(OwnedLoopbackListener bind, CancellationToken cancellationToken)
        {
            var state = new ScriptedOrdersState();
            var builder = WebApplication.CreateSlimBuilder();
            _ = builder.WebHost.ConfigureKestrel(options =>
                options.Listen(bind.EndPoint, listen => listen.Protocols = HttpProtocols.Http2));
            _ = builder.Services.AddGrpc();
            _ = builder.Services.AddSingleton(state);
            OwnedLoopbackListener.Attach(builder.Services, bind);
            var application = builder.Build();
            try
            {
                _ = application.MapGrpcService<ScriptedOrdersService>();
                await application.StartAsync(cancellationToken).ConfigureAwait(false);
                return new ScriptedOrdersServer(application, state);
            }
            catch (Exception failure)
            {
                await CommerceFixtureCleanup.AfterFailureAsync(failure, application).ConfigureAwait(false);
                throw;
            }
        }

        internal void Respond(bool eligible, string? errorTrailer) => _state.Respond(eligible, errorTrailer);
    }

    /// <summary>The latest reply the scripted Orders service returns and how many checks it served.</summary>
    private sealed class ScriptedOrdersState
    {
        private readonly Lock _gate = new();
        private bool _eligible;
        private string? _errorTrailer;
        private int _checks;

        internal int Checks
        {
            get
            {
                lock (_gate)
                {
                    return _checks;
                }
            }
        }

        internal void Respond(bool eligible, string? errorTrailer)
        {
            lock (_gate)
            {
                _eligible = eligible;
                _errorTrailer = errorTrailer;
            }
        }

        internal (bool Eligible, string? ErrorTrailer) Next()
        {
            lock (_gate)
            {
                _checks++;
                return (_eligible, _errorTrailer);
            }
        }
    }

    /// <summary>Returns the currently scripted Orders eligibility and optional contradictory trailer.</summary>
    /// <param name="state">The scripted reply state.</param>
    private sealed class ScriptedOrdersService(ScriptedOrdersState state) : OrdersV2.Orders.OrdersBase
    {
        /// <inheritdoc/>
        public override Task<OrdersV2.CheckCurrentEntitlementResponse> CheckCurrentEntitlement(
            OrdersV2.CheckCurrentEntitlementRequest request,
            ServerCallContext context)
        {
            ArgumentNullException.ThrowIfNull(request);
            ArgumentNullException.ThrowIfNull(context);
            var (eligible, errorTrailer) = state.Next();
            if (errorTrailer is not null)
            {
                context.ResponseTrailers.Add(CommerceRpc.ErrorTrailer, errorTrailer);
            }

            return Task.FromResult(new OrdersV2.CheckCurrentEntitlementResponse { Eligible = eligible });
        }
    }

    private sealed record CurrentGrantSnapshot(string Document, uint Revision, long TotalGrants);
}
