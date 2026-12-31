#pragma warning disable IDE0058, MA0051, SA1204, SA1600, SA1611, SA1615, SA1642, VSTHRD202
using Commerce.IntegrationTests.Infrastructure;
using Grpc.Core;
using JasperFx;
using JasperFx.CodeGeneration;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Teck.Cloud.Commerce.Contracts;
using Wolverine;
using Xunit;

namespace Commerce.IntegrationTests.Tests;

/// <summary>Proves private RPC authorization denies before directory, database, mutation or down-call access.</summary>
/// <param name="keycloak">The shared disposable identity provider.</param>
[Collection(CommerceIntegrationSuite.Name)]
public sealed class CommercePrivateRpcDenialTests(CommerceKeycloakFixture keycloak)
{
    private const string OrdersPath = "/teck.cloud.commerce.orders.v2.Orders/CheckCurrentEntitlement";
    private const string LicenseReadPath = "/teck.cloud.commerce.licensing.v2.Licensing/GetCurrentLicense";
    private const string LicenseVerifyPath = "/teck.cloud.commerce.licensing.v2.Licensing/VerifyLicense";

    private PrivateRpcDataAccessWitness _witness = null!;

    /// <summary>Runs both denial classes and authorized controls with one request-attributed witness.</summary>
    /// <returns>The private RPC ordering proof.</returns>
    [Fact]
    public async Task PrivateRpcDenialsPrecedeBusinessDataAccess()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var witness = new PrivateRpcDataAccessWitness();
        _witness = witness;
        await using var stack = await CommerceStack.StartAsync(keycloak, cancellationToken, witness).ConfigureAwait(true);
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
        var revision = await CommerceFlow.DesiredRevisionAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        var tenant = keycloak.CustomerA.TenantId;
        var licenseDocument = (await CommerceFlow.CustomerOrderAsync(customer, customerToken, checkout.OrderId, cancellationToken).ConfigureAwait(true))["license"]!["document"]!.GetValue<string>();
        var licensingWorkload = await CommerceFlow.LicensingWorkloadTokenAsync(keycloak, cancellationToken).ConfigureAwait(true);
        var ordersWorkload = await CommerceFlow.WorkloadTokenAsync(keycloak, cancellationToken).ConfigureAwait(true);
        var secondRealmOrdersWorkload = await keycloak.SecondRealmOrdersWorkloadTokenAsync(cancellationToken).ConfigureAwait(true);
        var secondRealmLicensingWorkload = await keycloak.SecondRealmLicensingWorkloadTokenAsync(cancellationToken).ConfigureAwait(true);
        var wrongOrdersWorkload = await keycloak.WrongOrdersWorkloadTokenAsync(cancellationToken).ConfigureAwait(true);
        var wrongLicensingWorkload = await keycloak.WrongLicensingWorkloadTokenAsync(cancellationToken).ConfigureAwait(true);
        var licensingWithoutEntitlement = await keycloak.LicensingWorkloadTokenWithoutEntitlementAsync(cancellationToken).ConfigureAwait(true);
        var ordersWithoutRead = await keycloak.OrdersWorkloadTokenWithoutLicenseRoleAsync(CommerceAuth.LicenseReadPermission, cancellationToken).ConfigureAwait(true);
        var ordersWithoutVerify = await keycloak.OrdersWorkloadTokenWithoutLicenseRoleAsync(CommerceAuth.LicenseVerifyPermission, cancellationToken).ConfigureAwait(true);

        await AssertDeniedAsync(
            OrdersPath,
            StatusCode.Unauthenticated,
            CommerceErrorCodes.Unauthenticated,
            traceId => CommerceFlow.CheckEntitlementAsync(stack, token: null, tenant, checkout.OrderId, checkout.SubscriptionId, revision, cancellationToken, traceId)).ConfigureAwait(true);
        await AssertDeniedAsync(
            LicenseReadPath,
            StatusCode.Unauthenticated,
            CommerceErrorCodes.Unauthenticated,
            traceId => CommerceFlow.GetCurrentLicenseWithTokenAsync(stack, token: null, tenant, checkout.OrderId, checkout.SubscriptionId, revision, cancellationToken, traceId)).ConfigureAwait(true);
        await AssertDeniedAsync(
            LicenseVerifyPath,
            StatusCode.Unauthenticated,
            CommerceErrorCodes.Unauthenticated,
            traceId => CommerceFlow.VerifyWithTokenAsync(stack, token: null, licenseDocument, tenant, checkout.SubscriptionId, cancellationToken, traceId)).ConfigureAwait(true);
        await AssertDeniedAsync(
            OrdersPath,
            StatusCode.PermissionDenied,
            CommerceErrorCodes.Forbidden,
            traceId => CommerceFlow.CheckEntitlementAsync(stack, licensingWithoutEntitlement, tenant, checkout.OrderId, checkout.SubscriptionId, revision, cancellationToken, traceId)).ConfigureAwait(true);
        await AssertDeniedAsync(
            LicenseReadPath,
            StatusCode.PermissionDenied,
            CommerceErrorCodes.Forbidden,
            traceId => CommerceFlow.GetCurrentLicenseWithTokenAsync(stack, ordersWithoutRead, tenant, checkout.OrderId, checkout.SubscriptionId, revision, cancellationToken, traceId)).ConfigureAwait(true);
        await AssertDeniedAsync(
            LicenseVerifyPath,
            StatusCode.PermissionDenied,
            CommerceErrorCodes.Forbidden,
            traceId => CommerceFlow.VerifyWithTokenAsync(stack, ordersWithoutVerify, licenseDocument, tenant, checkout.SubscriptionId, cancellationToken, traceId)).ConfigureAwait(true);

        await AssertDeniedAsync(
            OrdersPath,
            StatusCode.Unauthenticated,
            CommerceErrorCodes.Unauthenticated,
            traceId => CommerceFlow.CheckEntitlementAsync(stack, secondRealmLicensingWorkload, tenant, checkout.OrderId, checkout.SubscriptionId, revision, cancellationToken, traceId)).ConfigureAwait(true);
        await AssertDeniedAsync(
            LicenseReadPath,
            StatusCode.Unauthenticated,
            CommerceErrorCodes.Unauthenticated,
            traceId => CommerceFlow.GetCurrentLicenseWithTokenAsync(stack, secondRealmOrdersWorkload, tenant, checkout.OrderId, checkout.SubscriptionId, revision, cancellationToken, traceId)).ConfigureAwait(true);
        await AssertDeniedAsync(
            LicenseVerifyPath,
            StatusCode.Unauthenticated,
            CommerceErrorCodes.Unauthenticated,
            traceId => CommerceFlow.VerifyWithTokenAsync(stack, secondRealmOrdersWorkload, licenseDocument, tenant, checkout.SubscriptionId, cancellationToken, traceId)).ConfigureAwait(true);
        await AssertDeniedAsync(
            OrdersPath,
            StatusCode.PermissionDenied,
            CommerceErrorCodes.Forbidden,
            traceId => CommerceFlow.CheckEntitlementAsync(stack, wrongOrdersWorkload, tenant, checkout.OrderId, checkout.SubscriptionId, revision, cancellationToken, traceId)).ConfigureAwait(true);
        await AssertDeniedAsync(
            LicenseReadPath,
            StatusCode.PermissionDenied,
            CommerceErrorCodes.Forbidden,
            traceId => CommerceFlow.GetCurrentLicenseWithTokenAsync(stack, wrongLicensingWorkload, tenant, checkout.OrderId, checkout.SubscriptionId, revision, cancellationToken, traceId)).ConfigureAwait(true);
        await AssertDeniedAsync(
            LicenseVerifyPath,
            StatusCode.PermissionDenied,
            CommerceErrorCodes.Forbidden,
            traceId => CommerceFlow.VerifyWithTokenAsync(stack, wrongLicensingWorkload, licenseDocument, tenant, checkout.SubscriptionId, cancellationToken, traceId)).ConfigureAwait(true);

        var (ordersEligible, ordersCounts) = await MeasureAsync(
            OrdersPath,
            traceId => CommerceFlow.CheckEntitlementAsync(stack, licensingWorkload, tenant, checkout.OrderId, checkout.SubscriptionId, revision, cancellationToken, traceId)).ConfigureAwait(true);
        ordersEligible.ShouldBeTrue();
        AssertAuthorized(ordersCounts, downCall: false);
        var (read, readCounts) = await MeasureAsync(
            LicenseReadPath,
            traceId => CommerceFlow.GetCurrentLicenseWithTokenAsync(stack, ordersWorkload, tenant, checkout.OrderId, checkout.SubscriptionId, revision, cancellationToken, traceId),
            waitForDownCall: true).ConfigureAwait(true);
        read.License.ShouldNotBeNull();
        AssertAuthorized(readCounts, downCall: true);
        var (verified, verifyCounts) = await MeasureAsync(
            LicenseVerifyPath,
            traceId => CommerceFlow.VerifyWithTokenAsync(stack, ordersWorkload, licenseDocument, tenant, checkout.SubscriptionId, cancellationToken, traceId),
            waitForDownCall: true).ConfigureAwait(true);
        verified.Valid.ShouldBeTrue();
        AssertAuthorized(verifyCounts, downCall: true);

        var miss = await MeasureDeniedAsync(
            LicenseReadPath,
            StatusCode.NotFound,
            CommerceErrorCodes.NotFound,
            traceId => CommerceFlow.GetCurrentLicenseWithTokenAsync(stack, ordersWorkload, tenant, checkout.OrderId, checkout.SubscriptionId, revision + 1, cancellationToken, traceId)).ConfigureAwait(true);
        miss.Ingress.ShouldBe(1);
        miss.Completion.ShouldBe(1);
        miss.Directory.ShouldBeGreaterThan(0);
        miss.Database.ShouldBeGreaterThan(0);
        miss.Mutation.ShouldBe(0);
        miss.DownCall.ShouldBe(0);
    }

    /// <summary>Dynamic fixture validation translates only InvalidArgument and leaves the handler and data untouched.</summary>
    /// <returns>The isolated dynamic fixture assertion task.</returns>
    [Fact]
    public async Task DynamicValidationTranslatesInvalidArgumentWithoutHandlerOrProtectedRead()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var witness = new PrivateRpcDataAccessWitness();
        _witness = witness;
        await using var stack = await CommerceStack.StartAsync(
            keycloak,
            cancellationToken,
            dataAccessWitness: witness,
            configureOrdersWolverine: ConfigureDynamicValidation).ConfigureAwait(true);
        var customerToken = (await keycloak.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true)).AccessToken;
        using var customer = new CommerceHttp(stack.CustomerGatewayAddress);
        var checkout = await CommerceFlow.CreatePayableOrderAsync(
            stack,
            customer,
            customerToken,
            CommerceTestConfiguration.SharedOfferId,
            [],
            cancellationToken).ConfigureAwait(true);
        var tenant = keycloak.CustomerA.TenantId;
        var token = await CommerceFlow.LicensingWorkloadTokenAsync(keycloak, cancellationToken).ConfigureAwait(true);

        FixtureCheckCurrentEntitlementQueryValidator.Reset();
        var invalidTrace = Guid.NewGuid().ToString("N");
        using (var measurement = witness.Arm(invalidTrace, OrdersPath))
        {
            var error = await Should.ThrowAsync<RpcException>(() => CommerceFlow.CheckEntitlementAsync(
                stack,
                token,
                tenant,
                checkout.OrderId,
                checkout.SubscriptionId,
                uint.MaxValue,
                cancellationToken,
                invalidTrace)).ConfigureAwait(true);
            error.StatusCode.ShouldBe(StatusCode.InvalidArgument);
            CommerceRpc.ErrorCode(error).ShouldBe(CommerceErrorCodes.InvalidRequest);
            error.Status.Detail.ShouldBeEmpty();
            var transportTrailers = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "grpc-status",
                "grpc-message",
                "date",
                "server",
            };
            var applicationTrailers = error.Trailers
                .Where(trailer => !transportTrailers.Contains(trailer.Key))
                .ToArray();
            var trailer = applicationTrailers.ShouldHaveSingleItem();
            trailer.Key.ShouldBe(CommerceRpc.ErrorTrailer);
            trailer.Value.ShouldBe(CommerceErrorCodes.InvalidRequest);
            var counts = await measurement.WaitAsync(cancellationToken).ConfigureAwait(true);
            counts.Ingress.ShouldBe(1);
            counts.Completion.ShouldBe(1);
            counts.Directory.ShouldBe(2);
            counts.Database.ShouldBe(0);
            counts.Mutation.ShouldBe(0);
            counts.DownCall.ShouldBe(0);
        }

        FixtureCheckCurrentEntitlementQueryValidator.Invocations.ShouldBe(1);

        var desiredRevision = await CommerceFlow.DesiredRevisionAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        var controlTrace = Guid.NewGuid().ToString("N");
        using (var measurement = witness.Arm(controlTrace, OrdersPath))
        {
            var eligible = await CommerceFlow.CheckEntitlementAsync(
                stack,
                token,
                tenant,
                checkout.OrderId,
                checkout.SubscriptionId,
                desiredRevision,
                cancellationToken,
                controlTrace).ConfigureAwait(true);
            eligible.ShouldBeFalse();
            var counts = await measurement.WaitAsync(cancellationToken).ConfigureAwait(true);
            counts.Ingress.ShouldBe(1);
            counts.Completion.ShouldBe(1);
            counts.Directory.ShouldBe(2);
            counts.Database.ShouldBeGreaterThan(0);
            counts.Mutation.ShouldBe(0);
            counts.DownCall.ShouldBe(0);
        }

        FixtureCheckCurrentEntitlementQueryValidator.Invocations.ShouldBe(2);
    }

    private static void ConfigureDynamicValidation(WolverineOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _ = options.UseRuntimeCompilation();
        options.CodeGeneration.TypeLoadMode = TypeLoadMode.Dynamic;
        options.CodeGeneration.SourceCodeWritingEnabled = false;
        _ = options.Discovery.IncludeAssembly(typeof(CommercePrivateRpcDenialTests).Assembly);
        _ = options.Services.Configure<JasperFxOptions>(jasperFx =>
        {
            ConfigureDynamicProfile(jasperFx.Development);
            ConfigureDynamicProfile(jasperFx.Production);
        });
    }

    private static void ConfigureDynamicProfile(Profile profile)
    {
        profile.GeneratedCodeMode = TypeLoadMode.Dynamic;
        profile.SourceCodeWritingEnabled = false;
        profile.AssertAllPreGeneratedTypesExist = false;
    }

    private async Task AssertDeniedAsync(string path, StatusCode expected, string expectedCode, Func<string, Task> call)
    {
        var counts = await MeasureDeniedAsync(path, expected, expectedCode, call).ConfigureAwait(true);
        counts.Ingress.ShouldBe(1);
        counts.Completion.ShouldBe(1);
        counts.Directory.ShouldBe(0);
        counts.Database.ShouldBe(0);
        counts.Mutation.ShouldBe(0);
        counts.DownCall.ShouldBe(0);
    }

    private async Task<PrivateRpcDataAccessWitness.RequestCounts> MeasureDeniedAsync(
        string path,
        StatusCode expected,
        string expectedCode,
        Func<string, Task> call)
    {
        var traceId = Guid.NewGuid().ToString("N");
        using var measurement = _witness.Arm(traceId, path);
        var exception = await Should.ThrowAsync<RpcException>(() => call(traceId)).ConfigureAwait(true);
        exception.StatusCode.ShouldBe(expected);
        var actualCode = CommerceRpc.ReadErrorCode(exception.StatusCode, exception.Trailers);
        actualCode.ShouldBe(
            expectedCode,
            $"path={path}; status={exception.StatusCode}; trailers={string.Join('|', exception.Trailers.Select(static trailer => $"{trailer.Key}={trailer.Value}"))}; detail={exception.Status.Detail}");
        return await measurement.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
    }

    private async Task<(T Value, PrivateRpcDataAccessWitness.RequestCounts Counts)> MeasureAsync<T>(
        string path,
        Func<string, Task<T>> call,
        bool waitForDownCall = false)
    {
        var traceId = Guid.NewGuid().ToString("N");
        using var measurement = _witness.Arm(traceId, path);
        var value = await call(traceId).ConfigureAwait(true);
        if (waitForDownCall)
        {
            await measurement.WaitForDownCallAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
        }

        var counts = await measurement.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
        return (value, counts);
    }

    private static void AssertAuthorized(PrivateRpcDataAccessWitness.RequestCounts counts, bool downCall)
    {
        counts.Ingress.ShouldBe(1);
        counts.Completion.ShouldBe(1);
        counts.Directory.ShouldBeGreaterThan(0);
        counts.Database.ShouldBeGreaterThan(0);
        counts.Mutation.ShouldBe(0);
        counts.DownCall.ShouldBe(downCall ? 1 : 0);
    }
}
