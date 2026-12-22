using System.Globalization;
using System.Net.Sockets;
using System.Text.Json;
using Commerce.IntegrationTests.Infrastructure;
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

namespace Commerce.IntegrationTests.Tests;

/// <summary>Real hosts start only from the committed static Wolverine handler registries.</summary>
/// <param name="keycloak">The shared disposable identity provider.</param>
/// <remarks>
/// The filtered run asserts the <c language="csharp">Testing</c> profile the disposable stack passes to both hosts.
/// A disposable-copy negative control is
/// selected with <c language="csharp">COMMERCE_STATIC_NEGATIVE_CASE</c> = <c language="csharp">registry</c> (the unique
/// <c language="csharp">GeneratedHandlerRegistry.cs</c> removed) or <c language="csharp">adapter</c> (the generated handler adapter removed and
/// its single <c language="csharp">DynamicDependency</c> line removed), <c language="csharp">COMMERCE_STATIC_NEGATIVE_HOST</c> = <c language="csharp">Orders</c> or
/// <c language="csharp">Licensing</c>, plus the absolute <c language="csharp">TECK_COMMERCE_STATIC_ROOT</c> and untouched same-revision
/// <c language="csharp">TECK_COMMERCE_STATIC_PRISTINE_ROOT</c> copies. Unset means the positive startup run.
/// </remarks>
[Collection(CommerceIntegrationSuite.Name)]
public sealed class CommerceStaticStartupTests(CommerceKeycloakFixture keycloak)
{
    /// <summary>Both hosts attach their pre-generated registry without an assembly scan or dynamic code.</summary>
    /// <returns>The startup verification task.</returns>
    [Fact]
    public async Task StartsWithGeneratedRegistries()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var profile = CommerceStaticCase.ExpectedProfile();
        var negative = CommerceStaticCase.ReadNegative();
        if (negative is null)
        {
            var stack = await keycloak.StackAsync(cancellationToken).ConfigureAwait(true);
            AssertHost(stack.Orders, stack.OrdersLogs, CommerceStaticCase.Orders, profile);
            AssertHost(stack.Licensing, stack.LicensingLogs, CommerceStaticCase.Licensing, profile);
            await AssertStaticDispatchAsync(stack, cancellationToken).ConfigureAwait(true);
            return;
        }

        await AssertNegativeAsync(keycloak, negative, profile, cancellationToken).ConfigureAwait(true);
    }

    private static async Task AssertStaticDispatchAsync(CommerceStack stack, CancellationToken cancellationToken)
    {
        var tenant = stack.Keycloak.TenantOneId;
        var order = Guid.NewGuid();
        var subscription = Guid.NewGuid();
        await AssertAbsentAsync(stack, order, subscription, cancellationToken).ConfigureAwait(true);

        var licensing = await CommerceFlow.LicensingWorkloadTokenAsync(stack.Keycloak, cancellationToken).ConfigureAwait(true);
        var beforeOrders = stack.OrdersStoreReads.Sequence;
        var eligible = await CommerceFlow.CheckEntitlementAsync(stack, licensing, tenant, order, subscription, 1, cancellationToken).ConfigureAwait(true);
        eligible.ShouldBeFalse();
        stack.OrdersStoreReads.CorrelatedReads(beforeOrders, order, CommerceStoreReadObserver.OrdersTable).ShouldNotBeEmpty();

        var orders = await CommerceFlow.WorkloadTokenAsync(stack.Keycloak, cancellationToken).ConfigureAwait(true);
        var token = new JsonWebToken(orders);
        token.Azp.ShouldBe(stack.Keycloak.OrdersWorkloadClientId);
        token.Audiences.ShouldContain(CommerceAuth.LicensingGrpcAudience, StringComparer.Ordinal);
        using var payload = JsonDocument.Parse(Base64UrlEncoder.DecodeBytes(token.EncodedPayload));
        payload.RootElement.GetProperty("resource_access").GetProperty(CommerceAuth.LicensingGrpcAudience).GetProperty("roles")
            .EnumerateArray().ShouldContain(role => role.ValueEquals(CommerceAuth.LicenseReadPermission));
        var beforeLicensing = stack.LicensingStoreReads.Sequence;
        var miss = await CommerceFlow.GetCurrentLicenseMissWithTokenAsync(stack, orders, tenant, order, subscription, 1, cancellationToken).ConfigureAwait(true);
        miss.StatusCode.ShouldBe(StatusCode.NotFound);
        stack.LicensingStoreReads.CorrelatedReads(beforeLicensing, order, CommerceStoreReadObserver.LicenseGenerationsTable).ShouldNotBeEmpty();
        stack.LicensingStoreReads.CorrelatedReads(beforeLicensing, order, CommerceStoreReadObserver.LicenseGrantsTable).ShouldBeEmpty();
        await AssertAbsentAsync(stack, order, subscription, cancellationToken).ConfigureAwait(true);
    }

    private static async Task AssertAbsentAsync(CommerceStack stack, Guid order, Guid subscription, CancellationToken cancellationToken)
    {
        const string orders = """SELECT count(*) FROM orders."Orders" WHERE "Id" = $1 OR "SubscriptionId" = $2""";
        const string licensing = "SELECT (SELECT count(*) FROM licensing.license_generations WHERE order_id = $1 OR subscription_id = $2) + " +
            "(SELECT count(*) FROM licensing.license_grants WHERE order_id = $1 OR subscription_id = $2)";
        (await Db.ScalarAsync(stack.Postgres.Orders.ConnectionString, orders, cancellationToken, order, subscription).ConfigureAwait(true)).ShouldBe(0);
        (await Db.ScalarAsync(stack.Postgres.Licensing.ConnectionString, licensing, cancellationToken, order, subscription).ConfigureAwait(true)).ShouldBe(0);
    }

    private static void AssertHost(CommerceHost host, HostLogCapture logs, CommerceStaticHost expected, string profile)
    {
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
            .Where(message => message.Contains(CommerceStaticCase.RegistryLogPrefix, StringComparison.Ordinal))
            .ToArray();
        matches.Length.ShouldBe(1, because + " must attach the pre-generated registry exactly once on the initial start");
        HandlerCount(matches[0]).ShouldBeGreaterThan(0, because + " registry must list handler types");
        logs.AllMessages().ShouldNotContain(
            message => message.Contains(CommerceStaticCase.RegistryFallbackMessage, StringComparison.Ordinal),
            because + " must never fall back to an assembly scan");
    }

    private static int HandlerCount(string message)
    {
        var start = message.IndexOf(CommerceStaticCase.RegistryLogPrefix, StringComparison.Ordinal)
            + CommerceStaticCase.RegistryLogPrefix.Length;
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
        var other = CommerceStaticCase.Other(host);
        var registryLoss = string.Equals(selection.Kind, CommerceStaticCase.RegistryKind, StringComparison.Ordinal);
        var pristine = GeneratedHostTree.Read(selection.PristineRoot, host);
        var current = GeneratedHostTree.Read(selection.Root, host, removedRegistryPath: registryLoss ? pristine.RegistryPath : null);
        var pristineOther = GeneratedHostTree.Read(selection.PristineRoot, other);
        var currentOther = GeneratedHostTree.Read(selection.Root, other);
        GeneratedStartupControls.AssertUnchanged(pristineOther, currentOther, other.Name + " generated bytes for profile " + profile + " case " + selection.Kind);

        AdapterLoss? adapter = null;
        if (registryLoss)
        {
            GeneratedStartupControls.AssertRegistryRemoved(pristine, current, host);
        }
        else
        {
            adapter = GeneratedStartupControls.AssertAdapterRemoved(pristine, current, host);
        }

        var stack = await CommerceStack.StartDependenciesAsync(keycloak, cancellationToken).ConfigureAwait(true);
        await using var stackLease = stack.ConfigureAwait(false);
        await stack.ProvisionStoresAsync(cancellationToken).ConfigureAwait(true);
        await StartHostAsync(stack, other, cancellationToken).ConfigureAwait(true);
        AssertHostHeldBy(stack, other, profile);

        if (adapter is null)
        {
            var failure = await Should.ThrowAsync<InvalidOperationException>(() => StartHostAsync(stack, host, cancellationToken)).ConfigureAwait(true);
            failure.Message.StartsWith(CommerceStaticCase.RegistryGuardPrefix + " " + host.OwningAssemblyName, StringComparison.Ordinal).ShouldBeTrue(
                host.Name + " registry guard message for profile " + profile + " case " + selection.Kind + ": " + failure.Message);
            failure.Message.Contains(other.OwningAssemblyName, StringComparison.Ordinal).ShouldBeFalse(
                host.Name + " registry guard must name only its own host for profile " + profile + ": " + failure.Message);
        }
        else
        {
            var failure = await Should.ThrowAsync<MissingPreBuiltTypesException>(() => StartHostAsync(stack, host, cancellationToken)).ConfigureAwait(true);
            failure.Message.Contains(host.OwningAssemblyName, StringComparison.Ordinal).ShouldBeTrue(
                host.Name + " missing pre-built types must name the owning assembly for profile " + profile + ": " + failure.Message);
            failure.Message.Contains(" handled by " + host.HandlerTypeName + ".", StringComparison.Ordinal).ShouldBeTrue(
                host.Name + " missing pre-built types must name the chain for removed adapter " + adapter.FullName + " in profile " + profile + ": " + failure.Message);
        }

        await AssertNotListeningAsync(stack, host, cancellationToken).ConfigureAwait(true);
        AssertHostHeldBy(stack, other, profile);
    }

    private static void AssertHostHeldBy(CommerceStack stack, CommerceStaticHost expected, string profile) =>
        AssertHost(
            ReferenceEquals(expected, CommerceStaticCase.Orders) ? stack.Orders : stack.Licensing,
            ReferenceEquals(expected, CommerceStaticCase.Orders) ? stack.OrdersLogs : stack.LicensingLogs,
            expected,
            profile);

    private static Task StartHostAsync(CommerceStack stack, CommerceStaticHost host, CancellationToken cancellationToken) =>
        ReferenceEquals(host, CommerceStaticCase.Orders)
            ? stack.StartOrdersHostAsync(cancellationToken)
            : stack.StartLicensingHostAsync(cancellationToken);

    private static async Task AssertNotListeningAsync(CommerceStack stack, CommerceStaticHost host, CancellationToken cancellationToken)
    {
        var orders = ReferenceEquals(host, CommerceStaticCase.Orders);
        await AssertClosedAsync(host, orders ? stack.OrdersAddress : stack.LicensingAddress, cancellationToken).ConfigureAwait(true);
        if (orders)
        {
            await AssertClosedAsync(host, stack.OrdersHttpAddress, cancellationToken).ConfigureAwait(true);
        }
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
