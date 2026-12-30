using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Model;
using JasperFx.CodeGeneration.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Shouldly;
using Teck.Cloud.Commerce.Contracts;
using Wolverine.Runtime;
using Wolverine.Runtime.Handlers;
using Xunit;
using OrdersHostApi = Teck.Cloud.Commerce.Orders.Host.OrdersHost;

#pragma warning disable CA1707 // The suffix identifies the owning host in the extraction inventory.

namespace Orders.IntegrationTests;

/// <summary>Real Orders starts only from its committed static Wolverine handler registry.</summary>
/// <param name="keycloak">The shared disposable identity provider.</param>
/// <remarks>
/// The filtered run asserts the <c language="csharp">Testing</c> profile the disposable Orders harness passes to the host.
/// A disposable-copy negative control is selected with <c language="csharp">COMMERCE_STATIC_NEGATIVE_CASE</c> = <c language="csharp">registry</c>
/// (the unique <c language="csharp">GeneratedHandlerRegistry.cs</c> removed) or <c language="csharp">adapter</c> (the generated Orders handler adapter removed and
/// its single <c language="csharp">DynamicDependency</c> line removed), <c language="csharp">COMMERCE_STATIC_NEGATIVE_HOST</c> = <c language="csharp">Orders</c>,
/// plus the absolute <c language="csharp">TECK_COMMERCE_STATIC_ROOT</c> and untouched same-revision <c language="csharp">TECK_COMMERCE_STATIC_PRISTINE_ROOT</c> copies.
/// Unset means the positive startup run.
/// </remarks>
public sealed class OrdersStaticStartupTests(CommerceKeycloakFixture keycloak)
{
    /// <summary>The Orders host attaches its pre-generated registry without an assembly scan or dynamic code.</summary>
    /// <returns>The startup verification task.</returns>
    [Fact]
    public async Task StartsWithGeneratedRegistries_Orders()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var profile = OrdersStaticCase.ExpectedProfile();
        var negative = OrdersStaticCase.ReadNegative();
        if (negative is null)
        {
            await using var harness = await OrdersHarness.StartAsync(keycloak, cancellationToken).ConfigureAwait(true);
            AssertHost(harness.Orders, harness.OrdersLogs, profile);
            await AssertStaticDispatchAsync(harness, keycloak.TenantOneId, cancellationToken).ConfigureAwait(true);
            return;
        }

        await AssertNegativeAsync(keycloak, negative, profile, cancellationToken).ConfigureAwait(true);
    }

    private static async Task AssertStaticDispatchAsync(OrdersHarness harness, Guid tenant, CancellationToken cancellationToken)
    {
        var order = Guid.NewGuid();
        var subscription = Guid.NewGuid();
        await AssertAbsentAsync(harness, order, subscription, cancellationToken).ConfigureAwait(true);

        var token = await harness.LicensingWorkloadTokenAsync(cancellationToken).ConfigureAwait(true);
        var jwt = new JsonWebToken(token);
        jwt.Azp.ShouldBe(harness.Keycloak.LicensingWorkloadClientId);
        jwt.Audiences.ShouldContain(CommerceAuth.OrdersGrpcAudience, StringComparer.Ordinal);
        using var payload = JsonDocument.Parse(Base64UrlEncoder.DecodeBytes(jwt.EncodedPayload));
        payload.RootElement.GetProperty("resource_access").GetProperty(CommerceAuth.OrdersGrpcAudience).GetProperty("roles")
            .EnumerateArray().ShouldContain(role => role.ValueEquals(CommerceAuth.EntitlementCheckPermission));
        var before = harness.Store.Sequence;
        var eligible = await OrdersFlow.CheckEntitlementAsync(harness, token, tenant, order, subscription, 1, cancellationToken).ConfigureAwait(true);
        eligible.ShouldBeFalse();
        harness.Store.CorrelatedReads(before, order, OrdersStoreObserver.OrdersTable).ShouldNotBeEmpty();
        await AssertAbsentAsync(harness, order, subscription, cancellationToken).ConfigureAwait(true);

        var customer = await harness.CustomerTokenAsync(harness.Keycloak.CustomerA, cancellationToken).ConfigureAwait(true);
        using var http = harness.Http();
        var beforeInvalid = harness.Store.Sequence;
        var invalid = await http.GetAsync($"/v1/commerce/orders/{Guid.Empty:D}", customer, cancellationToken).ConfigureAwait(true);
        invalid.Status.ShouldBe(HttpStatusCode.BadRequest, invalid.Body);
        invalid.Code().ShouldBe(CommerceErrorCodes.InvalidRequest);
        harness.Store.CorrelatedReads(beforeInvalid, Guid.Empty).ShouldBeEmpty();
        var missingOrder = Guid.NewGuid();
        var beforeValid = harness.Store.Sequence;
        var valid = await http.GetAsync($"/v1/commerce/orders/{missingOrder:D}", customer, cancellationToken).ConfigureAwait(true);
        valid.Status.ShouldBe(HttpStatusCode.NotFound, valid.Body);
        valid.Code().ShouldBe(CommerceErrorCodes.NotFound);
        harness.Store.CorrelatedReads(beforeValid, missingOrder).ShouldNotBeEmpty();

        await AssertStaticStaffCatalogAsync(harness, http, tenant, cancellationToken).ConfigureAwait(true);
    }

    private static async Task AssertStaticStaffCatalogAsync(
        OrdersHarness harness,
        CommerceHttp http,
        Guid tenant,
        CancellationToken cancellationToken)
    {
        var staff = await harness.AdminTokenAsync(harness.Keycloak.StaffReadOnly, cancellationToken).ConfigureAwait(true);
        var response = await http.GetAsync(
            "/v1/admin/commerce/tenants/" + tenant.ToString("D") + "/catalog",
            staff,
            cancellationToken).ConfigureAwait(true);
        response.Status.ShouldBe(HttpStatusCode.OK, response.Body);
        response.MediaType.ShouldBe("application/json");
        var offers = response.Json()["offers"]!.AsArray();
        offers.Count.ShouldBe(2);
        var shared = offers[0]!;
        shared["offerId"]!.GetValue<string>().ShouldBe(CommerceTestConfiguration.SharedOfferId);
        shared["productFamilyId"]!.GetValue<string>().ShouldBe(CommerceTestConfiguration.FixtureProductFamilyId);
        shared["tier"]!.GetValue<string>().ShouldBe("shared");
        shared["basePrice"]!["amountMinor"]!.GetValue<long>().ShouldBe(1_000L);
        var dedicated = offers[1]!;
        dedicated["offerId"]!.GetValue<string>().ShouldBe(CommerceTestConfiguration.DedicatedOfferId);
        dedicated["productFamilyId"]!.GetValue<string>().ShouldBe(CommerceTestConfiguration.FixtureProductFamilyId);
        dedicated["tier"]!.GetValue<string>().ShouldBe("dedicated");
        dedicated["basePrice"]!["amountMinor"]!.GetValue<long>().ShouldBe(3_000L);
        dedicated["addOns"]!.AsArray().ShouldBeEmpty();
    }

    private static async Task AssertAbsentAsync(OrdersHarness harness, Guid order, Guid subscription, CancellationToken cancellationToken)
    {
        const string orders = """SELECT count(*) FROM orders."Orders" WHERE "Id" = $1 OR "SubscriptionId" = $2""";
        (await Db.ScalarAsync(harness.Postgres.Orders.ConnectionString, orders, cancellationToken, order, subscription).ConfigureAwait(true)).ShouldBe(0);
    }

    private static void AssertHost(CommerceHost host, HostLogCapture logs, string profile)
    {
        var expected = OrdersStaticCase.Host;
        var because = expected.Name + " startup verification for profile " + profile;
        host.IsRunning.ShouldBeTrue(because + " must be running");
        host.Application.Environment.EnvironmentName.ShouldBe(profile, because + " hosting environment");
        var runtime = host.Application.Services.GetRequiredService<IWolverineRuntime>();
        runtime.Options.ApplicationAssembly.ShouldBe(expected.OwningType.Assembly, because + " application assembly");
        runtime.Options.CodeGeneration.TypeLoadMode.ShouldBe(TypeLoadMode.Static, because + " type load mode");
        runtime.Options.CodeGeneration.SourceCodeWritingEnabled.ShouldBeFalse(because + " must not write generated sources");
        runtime.Options.ServiceLocationPolicy.ShouldBe(ServiceLocationPolicy.NotAllowed, because + " service location policy");
        AssertServiceLocationAllowlist(runtime, expected, because);
        AssertRegistryAttached(logs, because);
    }

    private static void AssertServiceLocationAllowlist(IWolverineRuntime runtime, CommerceStaticHost host, string because)
    {
        var sources = runtime.Options.CodeGeneration.Sources.OfType<LazyServiceLocationVariableSource>().ToArray();
        sources.Length.ShouldBe(host.AllowedServiceLocations.Count, because + " must register exactly the approved service-location sources");
        foreach (var type in host.AllowedServiceLocations)
        {
            sources.Count(source => source.Matches(type)).ShouldBe(1, because + " must allow exactly one source for " + type.FullName);
        }

        foreach (var source in sources)
        {
            host.AllowedServiceLocations.Count(source.Matches).ShouldBe(1, because + " has an unmatched service-location source");
        }
    }

    private static void AssertRegistryAttached(HostLogCapture logs, string because)
    {
        var matches = logs.Messages(1)
            .Where(message => message.Contains(OrdersStaticCase.RegistryLogPrefix, StringComparison.Ordinal))
            .ToArray();
        matches.Length.ShouldBe(1, because + " must attach the pre-generated registry exactly once on the initial start");
        HandlerCount(matches[0]).ShouldBeGreaterThan(0, because + " registry must list handler types");
        logs.AllMessages().ShouldNotContain(
            message => message.Contains(OrdersStaticCase.RegistryFallbackMessage, StringComparison.Ordinal),
            because + " must never fall back to an assembly scan");
    }

    private static int HandlerCount(string message)
    {
        var start = message.IndexOf(OrdersStaticCase.RegistryLogPrefix, StringComparison.Ordinal)
            + OrdersStaticCase.RegistryLogPrefix.Length;
        var end = message.IndexOf(" handler types", start, StringComparison.Ordinal);
        end.ShouldBeGreaterThan(start, "the registry log must report a handler count: " + message);
        return int.TryParse(message[start..end], NumberStyles.Integer, CultureInfo.InvariantCulture, out var count)
            ? count
            : throw new InvalidOperationException("Unparsable handler count in log: " + message);
    }

    private static async Task AssertNegativeAsync(
        CommerceKeycloakFixture keycloak,
        NegativeSelection selection,
        string profile,
        CancellationToken cancellationToken)
    {
        var host = selection.Host;
        var registryLoss = string.Equals(selection.Kind, OrdersStaticCase.RegistryKind, StringComparison.Ordinal);
        var pristine = GeneratedHostTree.Read(selection.PristineRoot, host);
        var current = GeneratedHostTree.Read(selection.Root, host, removedRegistryPath: registryLoss ? pristine.RegistryPath : null);
        var pristineSibling = GeneratedHostTree.Read(
            selection.PristineRoot,
            OrdersStaticCase.SiblingName,
            OrdersStaticCase.SiblingGeneratedRelativePath);
        var currentSibling = GeneratedHostTree.Read(
            selection.Root,
            OrdersStaticCase.SiblingName,
            OrdersStaticCase.SiblingGeneratedRelativePath);
        GeneratedStartupControls.AssertUnchanged(
            pristineSibling,
            currentSibling,
            OrdersStaticCase.SiblingName + " generated bytes for profile " + profile + " case " + selection.Kind);

        AdapterLoss? adapter = null;
        if (registryLoss)
        {
            GeneratedStartupControls.AssertRegistryRemoved(pristine, current, host);
        }
        else
        {
            adapter = GeneratedStartupControls.AssertAdapterRemoved(pristine, current, host);
        }

        var environment = new NegativeEnvironment();
        try
        {
            await environment.AssertRejectedAsync(keycloak, selection, adapter, profile, cancellationToken).ConfigureAwait(true);
        }
        finally
        {
            await environment.DisposeAsync().ConfigureAwait(true);
        }
    }

    private sealed class NegativeEnvironment : IAsyncDisposable
    {
        private readonly CommercePostgresFixture _postgres = new(provisionDedicatedStandby: false, ordersOnly: true);
        private readonly CommerceRabbitMqFixture _rabbit = new();
        private readonly CommerceRedisFixture _redis = new();
        private readonly StripeProviderFixture _stripe = new();
        private OwnedLoopbackListener? _grpc;
        private OwnedLoopbackListener? _http;
        private OwnedLoopbackListener? _licensing;

        /// <inheritdoc/>
        public ValueTask DisposeAsync() =>
            CommerceFixtureCleanup.DisposeAsync(_licensing, _http, _grpc, _stripe, _redis, _rabbit, _postgres);

        internal async Task AssertRejectedAsync(
            CommerceKeycloakFixture keycloak,
            NegativeSelection selection,
            AdapterLoss? adapter,
            string profile,
            CancellationToken cancellationToken)
        {
            await Task.WhenAll(
                _postgres.InitializeAsync().AsTask(),
                _rabbit.InitializeAsync().AsTask(),
                _redis.InitializeAsync().AsTask(),
                _stripe.InitializeAsync().AsTask()).ConfigureAwait(true);
            await OrdersHostApi.MigrateAsync(
                [
                    "--migrate",
                    CommerceTestConfiguration.Argument("ConnectionStrings:orders", _postgres.Orders.ConnectionString),
                    CommerceTestConfiguration.Argument("CommerceOrders:MessagingSchema", CommerceTestConfiguration.OrdersMessagingSchema),
                ],
                cancellationToken).ConfigureAwait(true);
            _grpc = await OwnedLoopbackListener.AllocateAsync(cancellationToken).ConfigureAwait(true);
            _http = await OwnedLoopbackListener.AllocateAsync(cancellationToken).ConfigureAwait(true);
            _licensing = await OwnedLoopbackListener.AllocateAsync(cancellationToken).ConfigureAwait(true);
            var grpcAddress = _grpc.Address;
            var httpAddress = _http.Address;
            var args = CommerceTestConfiguration.Orders(
                keycloak,
                _postgres,
                _rabbit,
                _redis,
                _stripe,
                grpcAddress,
                httpAddress,
                _licensing.Address);
            await AssertStartupRejectedAsync(selection, adapter, profile, args, _grpc, _http, grpcAddress, httpAddress, cancellationToken).ConfigureAwait(true);
            await _grpc.DisposeAsync().ConfigureAwait(true);
            _grpc = null;
            await _http.DisposeAsync().ConfigureAwait(true);
            _http = null;
            await AssertClosedAsync(selection.Host, grpcAddress, cancellationToken).ConfigureAwait(true);
            await AssertClosedAsync(selection.Host, httpAddress, cancellationToken).ConfigureAwait(true);
        }

        private static async Task AssertStartupRejectedAsync(
            NegativeSelection selection,
            AdapterLoss? adapter,
            string profile,
            string[] args,
            OwnedLoopbackListener grpc,
            OwnedLoopbackListener http,
            Uri grpcAddress,
            Uri httpAddress,
            CancellationToken cancellationToken)
        {
            var host = selection.Host;
            async Task StartAsync()
            {
                var started = await CommerceHost.StartAsync(
                    values => OrdersHostApi.Build(values, services => OwnedLoopbackListener.Attach(services, grpc, http)),
                    args,
                    httpAddress,
                    grpcAddress,
                    cancellationToken).ConfigureAwait(true);
                await started.DisposeAsync().ConfigureAwait(true);
            }

            if (adapter is null)
            {
                var failure = await Should.ThrowAsync<InvalidOperationException>(StartAsync).ConfigureAwait(true);
                failure.Message.StartsWith(OrdersStaticCase.RegistryGuardPrefix + " " + host.OwningAssemblyName, StringComparison.Ordinal).ShouldBeTrue(
                    host.Name + " registry guard message for profile " + profile + " case " + selection.Kind + ": " + failure.Message);
                failure.Message.Contains(OrdersStaticCase.SiblingName, StringComparison.Ordinal).ShouldBeFalse(
                    host.Name + " registry guard must name only its own host for profile " + profile + ": " + failure.Message);
                return;
            }

            var missing = await Should.ThrowAsync<MissingPreBuiltTypesException>(StartAsync).ConfigureAwait(true);
            missing.Message.Contains(host.OwningAssemblyName, StringComparison.Ordinal).ShouldBeTrue(
                host.Name + " missing pre-built types must name the owning assembly for profile " + profile + ": " + missing.Message);
            missing.Message.Contains(" handled by " + host.HandlerTypeName + ".", StringComparison.Ordinal).ShouldBeTrue(
                host.Name + " missing pre-built types must name the chain for removed adapter " + adapter.FullName + " in profile " + profile + ": " + missing.Message);
        }

        private static async Task AssertClosedAsync(CommerceStaticHost host, Uri address, CancellationToken cancellationToken)
        {
            using var client = new TcpClient();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(3));
            var refused = false;
            try
            {
                await client.ConnectAsync(address.Host, address.Port, deadline.Token).ConfigureAwait(true);
            }
            catch (SocketException)
            {
                refused = true;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                refused = true;
            }

            refused.ShouldBeTrue(host.Name + " must not bind " + address);
        }
    }
}
