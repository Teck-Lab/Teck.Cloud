#pragma warning disable CA1707, MA0004, VSTHRD111 // Preserve the acceptance witness names used by the migration ledger.
using Grpc.Core;
using Shouldly;
using Teck.Cloud.Commerce.Contracts;
using Teck.Cloud.Commerce.Licensing.V2;
using Xunit;
using Binding = Licensing.IntegrationTests.LicensingHarness.Binding;

namespace Licensing.IntegrationTests;

/// <summary>Proves the durable and cryptographic behavior of the two Licensing v2 operations.</summary>
/// <param name="keycloak">Disposable production-profile identity provider.</param>
[Collection(LicensingSuite.Name)]
public sealed class LicensingGenerationTests(CommerceKeycloakFixture keycloak)
{
    private const uint Initial = 5;
    private const uint Newer = 12;
    private const string ActiveGrants = "SELECT count(*) FROM licensing.license_grants WHERE tenant_id = $1 AND order_id = $2 AND subscription_id = $3 AND state = 'active' AND NOT is_deleted";
    private const string GrantState = "SELECT state FROM licensing.license_grants WHERE tenant_id = $1 AND order_id = $2 AND subscription_id = $3 AND desired_revision = $4 AND NOT is_deleted";

    /// <summary>A newer desired event supersedes the older document and leaves exactly one active grant.</summary>
    /// <returns>The wire and storage assertion task.</returns>
    [Fact]
    public async Task SupersededGenerationIsScopedMissAndOneActiveGrantRemains_Licensing()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var harness = await LicensingHarness.StartAsync(keycloak, ct);
        var binding = Binding.Create(keycloak.TenantOneId);
        var token = await harness.WorkloadTokenAsync(ct);
        var first = await IssueAndReadAsync(harness, binding, Initial, token, ct);
        var second = await IssueAndReadAsync(harness, binding, Newer, token, ct);
        second.Document.ShouldNotBe(first.Document, StringComparer.Ordinal);
        second.Revision.ShouldBe(first.Revision + 1);
        var attempts = harness.Orders.CallCount;

        await AssertFailureAsync(() => harness.ReadAsync(binding, Initial, LicensingHarness.Headers(token, binding, Initial), ct), StatusCode.NotFound, CommerceErrorCodes.NotFound);
        var foreign = binding with { TenantId = keycloak.TenantTwoId };
        await AssertFailureAsync(() => harness.ReadAsync(foreign, Newer, LicensingHarness.Headers(token, foreign, Newer), ct), StatusCode.NotFound, CommerceErrorCodes.NotFound);
        harness.Orders.CallCount.ShouldBe(attempts);
        var tenant = binding.TenantId.ToString("D");
        (await Db.ScalarAsync(harness.Database, ActiveGrants, ct, tenant, binding.OrderId, binding.SubscriptionId)).ShouldBe(1);
        (await Db.TextAsync(harness.Database, GrantState, ct, tenant, binding.OrderId, binding.SubscriptionId, (long)Initial)).ShouldBe("superseded");
        (await Db.TextAsync(harness.Database, GrantState, ct, tenant, binding.OrderId, binding.SubscriptionId, (long)Newer)).ShouldBe("active");
    }

    /// <summary>Invalid proofs never expose effective claims and a valid proof expires at its signed instant.</summary>
    /// <returns>The wire and storage assertion task.</returns>
    [Fact]
    public async Task LicenseVerificationRejectsTamperedExpiredWrongBindingAndSuperseded_Licensing()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var harness = await LicensingHarness.StartAsync(keycloak, ct);
        var binding = Binding.Create(keycloak.TenantOneId);
        var token = await harness.WorkloadTokenAsync(ct);
        var first = await IssueAndReadAsync(harness, binding, Initial, token, ct);
        var headers = LicensingHarness.Headers(token, binding, Initial);
        var valid = await harness.VerifyAsync(binding, first.Document, headers, ct);
        AssertVerified(valid, binding, first);
        var attempts = harness.Orders.CallCount;

        var otherTenant = binding with { TenantId = keycloak.TenantTwoId };
        var otherSubscription = binding with { SubscriptionId = Guid.NewGuid() };
        var tampered = first.Document.Replace(binding.TenantId.ToString("D"), otherTenant.TenantId.ToString("D"), StringComparison.Ordinal);
        tampered.ShouldNotBe(first.Document, StringComparer.Ordinal);
        AssertRejected(await harness.VerifyAsync(binding, tampered, headers, ct), RejectionCode.InvalidSignature);
        AssertRejected(await harness.VerifyAsync(otherTenant, first.Document, LicensingHarness.Headers(token, otherTenant, Initial), ct), RejectionCode.WrongBinding);
        AssertRejected(await harness.VerifyAsync(otherSubscription, first.Document, LicensingHarness.Headers(token, otherSubscription, Initial), ct), RejectionCode.WrongBinding);
        harness.Orders.CallCount.ShouldBe(attempts);

        var second = await IssueAndReadAsync(harness, binding, Newer, token, ct);
        AssertRejected(await harness.VerifyAsync(binding, first.Document, headers, ct), RejectionCode.Revoked);
        var secondHeaders = LicensingHarness.Headers(token, binding, Newer);
        AssertVerified(await harness.VerifyAsync(binding, second.Document, secondHeaders, ct), binding, second);
        attempts = harness.Orders.CallCount;
        harness.Clock.Advance(TimeSpan.FromHours(2));
        AssertRejected(await harness.VerifyAsync(binding, second.Document, secondHeaders, ct), RejectionCode.Expired);
        harness.Orders.CallCount.ShouldBe(attempts);
    }

    /// <summary>Real host restarts change trust, without recreating the grant database or broker.</summary>
    /// <returns>The wire and storage assertion task.</returns>
    [Fact]
    public async Task RotationKeepsTrustedK1ThenRejectsItAfterRemoval_Licensing()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var harness = await LicensingHarness.StartAsync(keycloak, ct);
        var binding = Binding.Create(keycloak.TenantOneId);
        var token = await harness.WorkloadTokenAsync(ct);
        var first = await IssueAndReadAsync(harness, binding, Initial, token, ct);
        first.KeyId.ShouldBe("K1");
        var firstHeaders = LicensingHarness.Headers(token, binding, Initial);

        await harness.RestartLicensingAsync("K2", harness.Keys.RotatedToK2(), ct);
        AssertVerified(await harness.VerifyAsync(binding, first.Document, firstHeaders, ct), binding, first);
        var second = await IssueAndReadAsync(harness, binding, Newer, token, ct);
        second.KeyId.ShouldBe("K2");
        second.Revision.ShouldBeGreaterThan(first.Revision);
        var secondHeaders = LicensingHarness.Headers(token, binding, Newer);
        AssertVerified(await harness.VerifyAsync(binding, second.Document, secondHeaders, ct), binding, second);

        await harness.RestartLicensingAsync("K2", harness.Keys.K2Only(), ct);
        AssertRejected(await harness.VerifyAsync(binding, first.Document, firstHeaders, ct), RejectionCode.UnknownKey);
        AssertVerified(await harness.VerifyAsync(binding, second.Document, secondHeaders, ct), binding, second);
    }

    /// <summary>The optional verification echo checks desired generation, not the signed revision.</summary>
    /// <returns>The wire and storage assertion task.</returns>
    [Fact]
    public async Task VerifyLicenseEchoComparesDesiredGenerationNotSignedRevision_Licensing()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var harness = await LicensingHarness.StartAsync(keycloak, ct);
        var binding = Binding.Create(keycloak.TenantOneId);
        var token = await harness.WorkloadTokenAsync(ct);
        var license = await IssueAndReadAsync(harness, binding, Newer, token, ct);
        license.Revision.ShouldNotBe(Newer);
        AssertVerified(await harness.VerifyAsync(binding, license.Document, LicensingHarness.Headers(token, binding, Newer), ct), binding, license);
        await AssertFailureAsync(() => harness.VerifyAsync(binding, license.Document, LicensingHarness.Headers(token, binding, license.Revision), ct), StatusCode.InvalidArgument, CommerceErrorCodes.InvalidRequest);
        harness.Orders.ReadAttempts().ShouldAllBe(attempt => attempt.Request.DesiredRevision == Newer);
    }

    /// <summary>A real transport outage fails both calls closed even with a valid stored grant.</summary>
    /// <returns>The wire and storage assertion task.</returns>
    [Fact]
    public async Task OrdersOutageFailsBothLicensingRpcsClosed_Licensing()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var harness = await LicensingHarness.StartAsync(keycloak, ct);
        var binding = Binding.Create(keycloak.TenantOneId);
        var token = await harness.WorkloadTokenAsync(ct);
        var license = await IssueAndReadAsync(harness, binding, Initial, token, ct);
        var headers = LicensingHarness.Headers(token, binding, Initial);
        AssertVerified(await harness.VerifyAsync(binding, license.Document, headers, ct), binding, license);
        AssertOrdersBinding(harness, binding);
        harness.Orders.Respond(new OrdersAuthority.Reply(Eligible: true, StatusCode.Unavailable, [CommerceErrorCodes.DependencyUnavailable]));
        await AssertUnavailableAsync(harness, binding, license, headers, ct);
        harness.Orders.CallCount.ShouldBe(4);
        await harness.StopOrdersAsync(ct);
        await AssertUnavailableAsync(harness, binding, license, headers, ct);
        harness.Orders.CallCount.ShouldBe(4);
    }

    /// <summary>An eligible response with a contradictory or malformed trailer cannot authorize either RPC.</summary>
    /// <returns>The wire and storage assertion task.</returns>
    [Fact]
    public async Task ContradictoryOrdersSuccessFailsBothLicensingRpcsClosed_Licensing()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var harness = await LicensingHarness.StartAsync(keycloak, ct);
        var binding = Binding.Create(keycloak.TenantOneId);
        var token = await harness.WorkloadTokenAsync(ct);
        var license = await IssueAndReadAsync(harness, binding, Initial, token, ct);
        var headers = LicensingHarness.Headers(token, binding, Initial);
        AssertVerified(await harness.VerifyAsync(binding, license.Document, headers, ct), binding, license);
        foreach (var trailer in new[] { CommerceErrorCodes.NotFound, "NOT-AN-ERROR-CODE" })
        {
            var before = harness.Orders.CallCount;
            harness.Orders.Respond(new OrdersAuthority.Reply(Eligible: true, ErrorCodes: [trailer]));
            await AssertUnavailableAsync(harness, binding, license, headers, ct);
            harness.Orders.CallCount.ShouldBe(before + 2);
        }

        harness.Orders.Respond(new OrdersAuthority.Reply(Eligible: false));
        await AssertFailureAsync(() => harness.ReadAsync(binding, Initial, headers, ct), StatusCode.NotFound, CommerceErrorCodes.NotFound);
        AssertRejected(await harness.VerifyAsync(binding, license.Document, headers, ct), RejectionCode.Revoked);
        AssertOrdersBinding(harness, binding);
    }

    internal static async Task AssertFailureAsync(Func<Task> call, StatusCode expected, string code)
    {
        var error = await Should.ThrowAsync<RpcException>(call);
        error.StatusCode.ShouldBe(expected);
        CommerceRpc.ReadErrorCode(error.StatusCode, error.Trailers).ShouldBe(code);
        error.Trailers.Where(trailer => string.Equals(trailer.Key, CommerceRpc.ErrorTrailer, StringComparison.Ordinal)).ShouldHaveSingleItem().Value.ShouldBe(code);
    }

    private static async Task<LicenseEnvelope> IssueAndReadAsync(
        LicensingHarness harness, Binding binding, uint revision, string token, CancellationToken cancellationToken)
    {
        await harness.IssueAsync(binding, revision, cancellationToken);
        var response = await harness.ReadAsync(binding, revision, LicensingHarness.Headers(token, binding, revision), cancellationToken);
        _ = response.License.ShouldNotBeNull();
        response.License.Document.ShouldNotBeNullOrWhiteSpace();
        return response.License;
    }

    private static void AssertVerified(VerifyLicenseResponse result, Binding binding, LicenseEnvelope license)
    {
        result.Valid.ShouldBeTrue();
        result.Rejection.ShouldBe(RejectionCode.Unspecified);
        _ = result.Claims.ShouldNotBeNull();
        result.Claims.TenantId.ShouldBe(binding.TenantId.ToString("D"));
        result.Claims.OrderId.ShouldBe(binding.OrderId.ToString("D"));
        result.Claims.SubscriptionId.ShouldBe(binding.SubscriptionId.ToString("D"));
        result.Claims.KeyId.ShouldBe(license.KeyId);
        result.Claims.Revision.ShouldBe(license.Revision);
        result.Claims.ExpiresAt.ShouldBe(license.ExpiresAt);
        result.Claims.Tier.ShouldBe(Tier.Shared);
        result.Claims.AddOnCodes.ShouldBeEmpty();
    }

    private static void AssertRejected(VerifyLicenseResponse result, RejectionCode reason)
    {
        result.Valid.ShouldBeFalse();
        result.Claims.ShouldBeNull();
        result.Rejection.ShouldBe(reason);
    }

    private static async Task AssertUnavailableAsync(
        LicensingHarness harness, Binding binding, LicenseEnvelope license, Metadata headers, CancellationToken cancellationToken)
    {
        await AssertFailureAsync(() => harness.ReadAsync(binding, Initial, headers, cancellationToken), StatusCode.Unavailable, CommerceErrorCodes.DependencyUnavailable);
        await AssertFailureAsync(() => harness.VerifyAsync(binding, license.Document, headers, cancellationToken), StatusCode.Unavailable, CommerceErrorCodes.DependencyUnavailable);
    }

    private static void AssertOrdersBinding(LicensingHarness harness, Binding binding)
    {
        var attempts = harness.Orders.ReadAttempts();
        attempts.ShouldNotBeEmpty();
        foreach (var attempt in attempts)
        {
            attempt.HasBearer.ShouldBeTrue();
            attempt.Request.TenantId.ShouldBe(binding.TenantId.ToString("D"));
            attempt.Request.OrderId.ShouldBe(binding.OrderId.ToString("D"));
            attempt.Request.SubscriptionId.ShouldBe(binding.SubscriptionId.ToString("D"));
            attempt.Request.DesiredRevision.ShouldBe(Initial);
            attempt.Tenant.ShouldBe(attempt.Request.TenantId);
            attempt.BoundTenant.ShouldBe(attempt.Request.TenantId);
            attempt.BoundOrder.ShouldBe(attempt.Request.OrderId);
            attempt.BoundSubscription.ShouldBe(attempt.Request.SubscriptionId);
            attempt.BoundRevision.ShouldBe("5");
        }
    }
}
