using System.Globalization;
using System.Net.Sockets;
using System.Text.Json;
using Grpc.Core;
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
using Binding = Licensing.IntegrationTests.LicensingHarness.Binding;
using LicensingHostApi = Teck.Cloud.Commerce.Licensing.Host.LicensingHost;

#pragma warning disable CA1707 // The suffix identifies the owning host in the extraction inventory.

namespace Licensing.IntegrationTests;

/// <summary>The real Licensing host starts only from its committed static Wolverine handler registry.</summary>
/// <param name="keycloak">The shared disposable identity provider.</param>
/// <remarks>
/// The filtered run asserts the <c language="csharp">Testing</c> profile the disposable Licensing harness passes to the host.
/// A disposable-copy negative control is selected with <c language="csharp">COMMERCE_STATIC_NEGATIVE_CASE</c> = <c language="csharp">registry</c>
/// (the unique <c language="csharp">GeneratedHandlerRegistry.cs</c> removed) or <c language="csharp">adapter</c> (the generated Licensing handler adapter removed and
/// its single <c language="csharp">DynamicDependency</c> line removed), <c language="csharp">COMMERCE_STATIC_NEGATIVE_HOST</c> = <c language="csharp">Licensing</c>,
/// plus the absolute <c language="csharp">TECK_COMMERCE_STATIC_ROOT</c> and untouched same-revision <c language="csharp">TECK_COMMERCE_STATIC_PRISTINE_ROOT</c> copies.
/// Unset means the positive startup run.
/// </remarks>
[Collection(LicensingSuite.Name)]
public sealed class LicensingStaticStartupTests(CommerceKeycloakFixture keycloak)
{
    private const uint Revision = 1;

    /// <summary>The Licensing host attaches its pre-generated registry without an assembly scan or dynamic code.</summary>
    /// <returns>The startup verification task.</returns>
    [Fact]
    public async Task StartsWithGeneratedRegistries_Licensing()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var profile = LicensingStaticCase.ExpectedProfile();
        var negative = LicensingStaticCase.ReadNegative();
        if (negative is null)
        {
            await using var harness = await LicensingHarness.StartAsync(keycloak, cancellationToken).ConfigureAwait(true);
            AssertHost(harness.Application, harness.Logs, profile);
            await AssertStaticDispatchAsync(harness, keycloak, keycloak.TenantOneId, cancellationToken).ConfigureAwait(true);
            return;
        }

        await AssertNegativeAsync(keycloak, negative, profile, cancellationToken).ConfigureAwait(true);
    }

    private static async Task AssertStaticDispatchAsync(
        LicensingHarness harness,
        CommerceKeycloakFixture keycloak,
        Guid tenant,
        CancellationToken cancellationToken)
    {
        var binding = Binding.Create(tenant);
        var token = await harness.WorkloadTokenAsync(cancellationToken).ConfigureAwait(true);
        var jwt = new JsonWebToken(token);
        jwt.Azp.ShouldBe(keycloak.OrdersWorkloadClientId);
        jwt.Audiences.ShouldContain(CommerceAuth.LicensingGrpcAudience, StringComparer.Ordinal);
        using var payload = JsonDocument.Parse(Base64UrlEncoder.DecodeBytes(jwt.EncodedPayload));
        payload.RootElement.GetProperty("resource_access").GetProperty(CommerceAuth.LicensingGrpcAudience).GetProperty("roles")
            .EnumerateArray().ShouldContain(role => role.ValueEquals(CommerceAuth.LicenseReadPermission));

        var before = harness.Store.Sequence;
        var ordersCalls = harness.Orders.CallCount;
        await LicensingGenerationTests.AssertFailureAsync(
            () => harness.ReadAsync(binding, Revision, LicensingHarness.Headers(token, binding, Revision), cancellationToken),
            StatusCode.NotFound,
            CommerceErrorCodes.NotFound).ConfigureAwait(true);
        harness.Orders.CallCount.ShouldBe(ordersCalls);
        harness.Store.CorrelatedReads(before, binding.OrderId, LicensingStoreObserver.LicenseGenerationsTable).ShouldNotBeEmpty();
        harness.Store.CorrelatedReads(before, binding.OrderId, LicensingStoreObserver.LicenseGrantsTable).ShouldBeEmpty();
        const string rowCountsSql = "SELECT (SELECT count(*) FROM licensing.license_generations WHERE order_id = $1 OR subscription_id = $2) + "
            + "(SELECT count(*) FROM licensing.license_grants WHERE order_id = $1 OR subscription_id = $2)";
        var rowCounts = await Db.ScalarAsync(
            harness.Database,
            rowCountsSql,
            cancellationToken,
            binding.OrderId,
            binding.SubscriptionId).ConfigureAwait(true);
        rowCounts.ShouldBe(0);
    }

    private static void AssertHost(Microsoft.AspNetCore.Builder.WebApplication application, HostLogCapture logs, string profile)
    {
        var expected = LicensingStaticCase.Host;
        var because = expected.Name + " startup verification for profile " + profile;
        application.Environment.EnvironmentName.ShouldBe(profile, because + " hosting environment");
        var runtime = application.Services.GetRequiredService<IWolverineRuntime>();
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
            .Where(message => message.Contains(LicensingStaticCase.RegistryLogPrefix, StringComparison.Ordinal))
            .ToArray();
        matches.Length.ShouldBe(1, because + " must attach the pre-generated registry exactly once on the initial start");
        HandlerCount(matches[0]).ShouldBeGreaterThan(0, because + " registry must list handler types");
        logs.AllMessages().ShouldNotContain(
            message => message.Contains(LicensingStaticCase.RegistryFallbackMessage, StringComparison.Ordinal),
            because + " must never fall back to an assembly scan");
    }

    private static int HandlerCount(string message)
    {
        var start = message.IndexOf(LicensingStaticCase.RegistryLogPrefix, StringComparison.Ordinal)
            + LicensingStaticCase.RegistryLogPrefix.Length;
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
        var registryLoss = string.Equals(selection.Kind, LicensingStaticCase.RegistryKind, StringComparison.Ordinal);
        var pristine = GeneratedHostTree.Read(selection.PristineRoot, host);
        var current = GeneratedHostTree.Read(selection.Root, host, removedRegistryPath: registryLoss ? pristine.RegistryPath : null);
        var pristineSibling = GeneratedHostTree.Read(
            selection.PristineRoot,
            LicensingStaticCase.SiblingName,
            LicensingStaticCase.SiblingGeneratedRelativePath);
        var currentSibling = GeneratedHostTree.Read(
            selection.Root,
            LicensingStaticCase.SiblingName,
            LicensingStaticCase.SiblingGeneratedRelativePath);
        GeneratedStartupControls.AssertUnchanged(
            pristineSibling,
            currentSibling,
            LicensingStaticCase.SiblingName + " generated bytes for profile " + profile + " case " + selection.Kind);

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
        private readonly CommercePostgresFixture _postgres = new(provisionDedicatedStandby: false);
        private readonly CommerceRabbitMqFixture _rabbit = new();
        private readonly CommerceRedisFixture _redis = new();
        private OwnedLoopbackListener? _grpc;
        private OwnedLoopbackListener? _orders;

        /// <inheritdoc/>
        public ValueTask DisposeAsync() => CommerceFixtureCleanup.DisposeAsync(_orders, _grpc, _redis, _rabbit, _postgres);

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
                _redis.InitializeAsync().AsTask()).ConfigureAwait(true);
            await LicensingHostApi.MigrateAsync(
                [
                    "--migrate",
                    CommerceTestConfiguration.Argument("ConnectionStrings:LicensingWrite", _postgres.Licensing.ConnectionString),
                ],
                cancellationToken).ConfigureAwait(true);
            _grpc = await OwnedLoopbackListener.AllocateAsync(cancellationToken).ConfigureAwait(true);
            _orders = await OwnedLoopbackListener.AllocateAsync(cancellationToken).ConfigureAwait(true);
            var grpcAddress = _grpc.Address;
            var keys = new CommerceKeyRing();
            var args = CommerceTestConfiguration.Licensing(
                keycloak,
                _postgres,
                _rabbit,
                _redis,
                grpcAddress,
                _orders.Address,
                keys.K1.KeyId,
                keys.Initial());
            await AssertStartupRejectedAsync(selection, adapter, profile, args, _grpc, grpcAddress, cancellationToken).ConfigureAwait(true);
            await _grpc.DisposeAsync().ConfigureAwait(true);
            _grpc = null;
            await AssertClosedAsync(selection.Host, grpcAddress, cancellationToken).ConfigureAwait(true);
        }

        private static async Task AssertStartupRejectedAsync(
            NegativeSelection selection,
            AdapterLoss? adapter,
            string profile,
            string[] args,
            OwnedLoopbackListener grpc,
            Uri grpcAddress,
            CancellationToken cancellationToken)
        {
            var host = selection.Host;
            async Task StartAsync()
            {
                var started = await CommerceHost.StartAsync(
                    values => LicensingHostApi.Build(values, services => OwnedLoopbackListener.Attach(services, grpc)),
                    args,
                    httpAddress: null,
                    grpcAddress,
                    cancellationToken).ConfigureAwait(true);
                await started.DisposeAsync().ConfigureAwait(true);
            }

            if (adapter is null)
            {
                var failure = await Should.ThrowAsync<InvalidOperationException>(StartAsync).ConfigureAwait(true);
                failure.Message.StartsWith(LicensingStaticCase.RegistryGuardPrefix + " " + host.OwningAssemblyName, StringComparison.Ordinal).ShouldBeTrue(
                    host.Name + " registry guard message for profile " + profile + " case " + selection.Kind + ": " + failure.Message);
                failure.Message.Contains(LicensingStaticCase.SiblingName, StringComparison.Ordinal).ShouldBeFalse(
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
