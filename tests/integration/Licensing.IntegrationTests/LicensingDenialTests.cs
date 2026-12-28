#pragma warning disable CA1707, MA0004, VSTHRD111 // Preserve the acceptance witness names used by the migration ledger.
using System.Text.Json;
using Grpc.Core;
using Microsoft.IdentityModel.JsonWebTokens;
using Shouldly;
using Teck.Cloud.Commerce.Contracts;
using Xunit;
using Binding = Licensing.IntegrationTests.LicensingHarness.Binding;

namespace Licensing.IntegrationTests;

/// <summary>Observes the real Licensing listener's authorization, directory, and binding boundaries.</summary>
/// <param name="keycloak">Disposable identity provider for both fixture realms.</param>
/// <param name="fixture">The Licensing deployment shared by these sequential denial witnesses.</param>
[Collection<LicensingSuite>]
public sealed class LicensingDenialTests(CommerceKeycloakFixture keycloak, LicensingDenialTests.Dependencies fixture)
    : IClassFixture<LicensingDenialTests.Dependencies>
{
    private const uint Revision = 7;
    private const string CountGrants = "SELECT count(*) FROM licensing.license_grants WHERE tenant_id = $1 AND order_id = $2 AND subscription_id = $3";

    /// <summary>Only admitted calls reach the directory or the grant store, and only current grants reach Orders.</summary>
    /// <returns>The boundary assertion task.</returns>
    [Fact]
    public async Task PrivateRpcDenialsPrecedeBusinessDataAccess_Licensing()
    {
        var ct = TestContext.Current.CancellationToken;
        var scenario = await DenialScenario.StartAsync(fixture, keycloak.TenantOneId, ct);
        var wrongAudience = await scenario.Harness.WrongAudienceTokenAsync(ct);
        var wrongParty = await keycloak.WrongLicensingWorkloadTokenAsync(ct);
        var foreignIssuer = await keycloak.SecondRealmOrdersWorkloadTokenAsync(ct);

        // A parallel collection could mint another test's token while a role is absent.
        var collection = TestContext.Current.TestCollection as Xunit.v3.ICoreTestCollection;
        collection.ShouldNotBeNull().DisableParallelization.ShouldBeTrue();
        var noRead = await keycloak.OrdersWorkloadTokenWithoutLicenseRoleAsync(CommerceAuth.LicenseReadPermission, ct);
        var noVerify = await keycloak.OrdersWorkloadTokenWithoutLicenseRoleAsync(CommerceAuth.LicenseVerifyPermission, ct);

        // Check a freshly issued token, since the scenario token predates both role changes.
        AssertWorkloadProfile(await scenario.Harness.WorkloadTokenAsync(ct), keycloak.Issuer, CommerceAuth.OrdersWorkloadClientId);

        foreach (var token in new[] { null, wrongAudience, foreignIssuer })
        {
            await scenario.DenyBothAsync(token, StatusCode.Unauthenticated, CommerceErrorCodes.Unauthenticated);
        }

        await scenario.DenyBothAsync(wrongParty, StatusCode.PermissionDenied, CommerceErrorCodes.Forbidden);
        await scenario.DenyAsync(verify: false, scenario.Headers(noRead), StatusCode.PermissionDenied, CommerceErrorCodes.Forbidden, directory: 0);
        await scenario.DenyAsync(verify: true, scenario.Headers(noVerify), StatusCode.PermissionDenied, CommerceErrorCodes.Forbidden, directory: 0);
        await scenario.DenyMissingBindingAsync();
        await scenario.CheckControlsAsync();
    }

    /// <summary>Authenticated requests cannot use a different order or subscription as a substitute binding.</summary>
    /// <returns>The boundary assertion task.</returns>
    [Fact]
    public async Task PrivateRpcsRejectWrongIdentityAndBindingBeforeWork_Licensing()
    {
        var ct = TestContext.Current.CancellationToken;
        var scenario = await DenialScenario.StartAsync(fixture, keycloak.TenantOneId, ct);
        await scenario.DenyBothAsync(bearer: null, StatusCode.Unauthenticated, CommerceErrorCodes.Unauthenticated);
        foreach (var key in new[] { CommerceAuth.OrderBindingMetadataKey, CommerceAuth.SubscriptionBindingMetadataKey })
        {
            await scenario.DenyAsync(verify: false, WithHeader(scenario.Headers(scenario.Token), key, Guid.NewGuid().ToString("D")), StatusCode.InvalidArgument, CommerceErrorCodes.InvalidRequest, directory: 1);
        }

        await scenario.DenyAsync(verify: true, WithHeader(scenario.Headers(scenario.Token), CommerceAuth.SubscriptionBindingMetadataKey, Guid.NewGuid().ToString("D")), StatusCode.InvalidArgument, CommerceErrorCodes.InvalidRequest, directory: 1);
        await scenario.DenyAsync(verify: true, WithHeader(scenario.Headers(scenario.Token), CommerceAuth.OrderBindingMetadataKey, "not-a-uuid"), StatusCode.InvalidArgument, CommerceErrorCodes.InvalidRequest, directory: 1);
        await scenario.DenyAsync(verify: false, WithHeader(scenario.Headers(scenario.Token), CommerceAuth.DesiredRevisionBindingMetadataKey, "8"), StatusCode.InvalidArgument, CommerceErrorCodes.InvalidRequest, directory: 1);
        await scenario.CheckControlsAsync();
    }

    /// <summary>The real private scheme rejects the other audience and the policy rejects a wrong authorized party.</summary>
    /// <returns>The boundary assertion task.</returns>
    [Fact]
    public async Task PrivateSchemesRejectWrongAudienceAndAuthorizedPartyBeforeHandler_Licensing()
    {
        var ct = TestContext.Current.CancellationToken;
        var scenario = await DenialScenario.StartAsync(fixture, keycloak.TenantOneId, ct);
        var wrongAudience = await scenario.Harness.WrongAudienceTokenAsync(ct);
        var wrongParty = await keycloak.WrongLicensingWorkloadTokenAsync(ct);
        var audiences = new JsonWebToken(wrongAudience).Audiences;
        audiences.ShouldContain(CommerceAuth.OrdersGrpcAudience, StringComparer.Ordinal);
        audiences.ShouldNotContain(CommerceAuth.LicensingGrpcAudience, StringComparer.Ordinal);
        AssertWorkloadProfile(wrongParty, keycloak.Issuer, expectedParty: "commerce-wrong-licensing-client");
        await scenario.DenyBothAsync(wrongAudience, StatusCode.Unauthenticated, CommerceErrorCodes.Unauthenticated);
        await scenario.DenyBothAsync(wrongParty, StatusCode.PermissionDenied, CommerceErrorCodes.Forbidden);
        await scenario.CheckControlsAsync();
    }

    /// <summary>Both operations require the designated workload even when a different client carries their roles.</summary>
    /// <returns>The boundary assertion task.</returns>
    [Fact]
    public async Task InternalPoliciesRequireDesignatedWorkloads_Licensing()
    {
        var ct = TestContext.Current.CancellationToken;
        var scenario = await DenialScenario.StartAsync(fixture, keycloak.TenantOneId, ct);
        var wrongParty = await keycloak.WrongLicensingWorkloadTokenAsync(ct);
        AssertWorkloadProfile(scenario.Token, keycloak.Issuer, CommerceAuth.OrdersWorkloadClientId);
        AssertWorkloadProfile(wrongParty, keycloak.Issuer, expectedParty: "commerce-wrong-licensing-client");
        await scenario.DenyBothAsync(wrongParty, StatusCode.PermissionDenied, CommerceErrorCodes.Forbidden);
        await scenario.CheckControlsAsync();
    }

    /// <summary>A same-realm staff token without roles is denied by both Licensing RPCs.</summary>
    /// <returns>The boundary assertion task.</returns>
    [Fact]
    public async Task SameRealmStaffWithoutRolesIsDeniedAtEveryCommerceBoundary_Licensing()
    {
        var ct = TestContext.Current.CancellationToken;
        var scenario = await DenialScenario.StartAsync(fixture, keycloak.TenantOneId, ct);
        var staff = await keycloak.StaffTokenWithoutRolesAsync(ct);
        new JsonWebToken(staff).Issuer.ShouldBe(keycloak.Issuer.ToString());
        await scenario.DenyBothAsync(staff, StatusCode.Unauthenticated, CommerceErrorCodes.Unauthenticated);
        await scenario.CheckControlsAsync();
    }

    /// <summary>Both RPCs reject the second issuer even if its signing key, audience, party, and roles match.</summary>
    /// <returns>The boundary assertion task.</returns>
    [Fact]
    public async Task SecondRealmSignedTokenIsDeniedOnEveryCommerceBoundary_Licensing()
    {
        var ct = TestContext.Current.CancellationToken;
        var scenario = await DenialScenario.StartAsync(fixture, keycloak.TenantOneId, ct);
        var token = await keycloak.SecondRealmOrdersWorkloadTokenAsync(ct);
        AssertWorkloadProfile(token, keycloak.SecondRealmIssuer, CommerceAuth.OrdersWorkloadClientId);
        new JsonWebToken(token).Kid.ShouldBe(new JsonWebToken(scenario.Token).Kid);
        await scenario.DenyBothAsync(token, StatusCode.Unauthenticated, CommerceErrorCodes.Unauthenticated);
        await scenario.CheckControlsAsync();
    }

    /// <summary>Both private RPCs reject a tenant binding inconsistent with the requested tenant.</summary>
    /// <returns>The boundary assertion task.</returns>
    [Fact]
    public async Task BindingTenantMetadataMustMatchRequestedTenant_Licensing()
    {
        var ct = TestContext.Current.CancellationToken;
        var scenario = await DenialScenario.StartAsync(fixture, keycloak.TenantOneId, ct);
        foreach (var verify in new[] { false, true })
        {
            var headers = WithHeader(scenario.Headers(scenario.Token), CommerceAuth.TenantBindingMetadataKey, keycloak.TenantTwoId.ToString("D"));
            await scenario.DenyAsync(verify, headers, StatusCode.InvalidArgument, CommerceErrorCodes.InvalidRequest, directory: 1);
        }

        await scenario.CheckControlsAsync();
    }

    private static Metadata WithHeader(Metadata headers, string key, string? value)
    {
        _ = headers.Remove(headers.Single(header => string.Equals(header.Key, key, StringComparison.Ordinal)));
        if (value is not null)
        {
            headers.Add(key, value);
        }

        return headers;
    }

    private static void AssertWorkloadProfile(string token, Uri issuer, string expectedParty)
    {
        var jwt = new JsonWebToken(token);
        jwt.Issuer.ShouldBe(issuer.ToString());
        jwt.Audiences.ShouldContain(CommerceAuth.LicensingGrpcAudience, StringComparer.Ordinal);
        jwt.Azp.ShouldBe(expectedParty);
        using var access = JsonDocument.Parse(jwt.GetClaim("resource_access").Value);
        var roles = access.RootElement.GetProperty(CommerceAuth.LicensingGrpcAudience).GetProperty("roles")
            .EnumerateArray().Select(role => role.GetString()).OfType<string>().ToArray();
        roles.ShouldContain(CommerceAuth.LicenseReadPermission, StringComparer.Ordinal);
        roles.ShouldContain(CommerceAuth.LicenseVerifyPermission, StringComparer.Ordinal);
    }

    /// <summary>Reuses the real dependencies within the denial class; each test issues a new binding.</summary>
    /// <param name="keycloak">The identity provider owned by the collection.</param>
    public sealed class Dependencies(CommerceKeycloakFixture keycloak) : IAsyncLifetime
    {
        internal LicensingHarness Harness { get; private set; } = null!;

        internal LicensingAccessObserver Observer { get; } = new();

        /// <inheritdoc/>
        public async ValueTask InitializeAsync() => Harness = await LicensingHarness.StartAsync(keycloak, TestContext.Current.CancellationToken, Observer);

        /// <inheritdoc/>
        public ValueTask DisposeAsync() => Harness is { } harness ? harness.DisposeAsync() : ValueTask.CompletedTask;
    }

    private sealed class DenialScenario(
        LicensingHarness harness, LicensingAccessObserver observer, Binding binding, string token, string document, CancellationToken cancellationToken)
    {
        internal LicensingHarness Harness { get; } = harness;

        internal string Token { get; } = token;

        internal static async Task<DenialScenario> StartAsync(Dependencies fixture, Guid tenantId, CancellationToken cancellationToken)
        {
            var harness = fixture.Harness;
            var binding = Binding.Create(tenantId);
            var token = await harness.WorkloadTokenAsync(cancellationToken);
            await harness.IssueAsync(binding, Revision, cancellationToken);
            var reply = await harness.ReadAsync(binding, Revision, LicensingHarness.Headers(token, binding, Revision), cancellationToken);
            return new DenialScenario(harness, fixture.Observer, binding, token, reply.License.Document, cancellationToken);
        }

        internal Metadata Headers(string? bearer) => LicensingHarness.Headers(bearer, binding, Revision);

        internal async Task DenyBothAsync(string? bearer, StatusCode status, string code)
        {
            await DenyAsync(verify: false, Headers(bearer), status, code, directory: 0);
            await DenyAsync(verify: true, Headers(bearer), status, code, directory: 0);
        }

        internal async Task DenyMissingBindingAsync()
        {
            foreach (var key in new[] { CommerceAuth.TenantBindingMetadataKey, CommerceAuth.SubscriptionBindingMetadataKey })
            {
                await DenyAsync(verify: false, WithHeader(Headers(Token), key, value: null), StatusCode.InvalidArgument, CommerceErrorCodes.InvalidRequest, directory: 0);
                await DenyAsync(verify: true, WithHeader(Headers(Token), key, value: null), StatusCode.InvalidArgument, CommerceErrorCodes.InvalidRequest, directory: 0);
            }

            await DenyAsync(verify: false, WithHeader(Headers(Token), CommerceAuth.OrderBindingMetadataKey, value: null), StatusCode.InvalidArgument, CommerceErrorCodes.InvalidRequest, directory: 1);
        }

        internal async Task DenyAsync(bool verify, Metadata headers, StatusCode status, string code, int directory)
        {
            var calls = Harness.Orders.CallCount;
            var measurement = observer.Arm(headers);
            await LicensingGenerationTests.AssertFailureAsync(
                () => verify ? Harness.VerifyAsync(binding, document, headers, cancellationToken) : Harness.ReadAsync(binding, Revision, headers, cancellationToken),
                status,
                code);
            await CompleteAsync(measurement);
            measurement.Directory.ShouldBe(directory);
            measurement.Commands.ShouldBe(0);
            Harness.Orders.CallCount.ShouldBe(calls);
        }

        internal async Task CheckControlsAsync()
        {
            var calls = Harness.Orders.CallCount;
            var read = Headers(Token);
            var readMeasurement = observer.Arm(read);
            var result = await Harness.ReadAsync(binding, Revision, read, cancellationToken);
            result.License.Document.ShouldBe(document);
            await CompleteAsync(readMeasurement);
            readMeasurement.Directory.ShouldBeGreaterThan(0);
            readMeasurement.Commands.ShouldBeGreaterThan(0);
            Harness.Orders.CallCount.ShouldBe(calls + 1);

            var verify = Headers(Token);
            var verifyMeasurement = observer.Arm(verify);
            var verified = await Harness.VerifyAsync(binding, document, verify, cancellationToken);
            verified.Valid.ShouldBeTrue();
            await CompleteAsync(verifyMeasurement);
            verifyMeasurement.Directory.ShouldBeGreaterThan(0);
            verifyMeasurement.Commands.ShouldBeGreaterThan(0);
            Harness.Orders.CallCount.ShouldBe(calls + 2);

            var missHeaders = LicensingHarness.Headers(Token, binding, Revision + 1);
            var missMeasurement = observer.Arm(missHeaders);
            await LicensingGenerationTests.AssertFailureAsync(() => Harness.ReadAsync(binding, Revision + 1, missHeaders, cancellationToken), StatusCode.NotFound, CommerceErrorCodes.NotFound);
            await CompleteAsync(missMeasurement);
            missMeasurement.Directory.ShouldBeGreaterThan(0);
            missMeasurement.Commands.ShouldBeGreaterThan(0);
            Harness.Orders.CallCount.ShouldBe(calls + 2);
            (await Db.ScalarAsync(Harness.Database, CountGrants, cancellationToken, binding.TenantId.ToString("D"), binding.OrderId, binding.SubscriptionId)).ShouldBe(1);
        }

        private async Task CompleteAsync(LicensingAccessObserver.Measurement measurement)
        {
            await measurement.Completion.Task.WaitAsync(TimeSpan.FromSeconds(10), TimeProvider.System, cancellationToken);
            measurement.Ingress.ShouldBe(1);
            measurement.Mutations.ShouldBe(0);
        }
    }
}
