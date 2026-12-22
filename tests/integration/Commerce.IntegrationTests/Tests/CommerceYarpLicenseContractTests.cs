using System.Net;
using Commerce.IntegrationTests.Gateway;
using Commerce.IntegrationTests.Infrastructure;
using Grpc.Core;
using Shouldly;
using Teck.Cloud.Commerce.Contracts;
using Xunit;

namespace Commerce.IntegrationTests.Tests;

/// <summary>Real YARP customer gateway -> real Orders HTTP -> Licensing confirmation contract.</summary>
/// <param name="keycloak">The shared disposable identity provider.</param>
[Collection(CommerceIntegrationSuite.Name)]
public sealed class CommerceYarpLicenseContractTests(CommerceKeycloakFixture keycloak)
{
    /// <summary>A valid initial Licensing forbidden result stays an ordinary 403 with no reread.</summary>
    /// <returns>The initial-forbidden assertion task.</returns>
    [Fact]
    public async Task InitialForbiddenThroughRealYarpIs403WithoutReread()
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
        var desired = await CommerceFlow.DesiredRevisionAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);

        await stack.Licensing.StopAsync(cancellationToken).ConfigureAwait(true);
        try
        {
            await using var fake = await FakeLicensingServer.StartAsync(
                stack.LicensingBind,
                new FakeCommerceScript().License(
                    checkout.OrderId.ToString("D"),
                    desired,
                    LicenseReply.Error(StatusCode.PermissionDenied, CommerceErrorCodes.Forbidden)),
                cancellationToken).ConfigureAwait(true);
            var response = await customer.GetAsync(
                "/v1/commerce/orders/" + checkout.OrderId.ToString("D"),
                customerToken,
                cancellationToken).ConfigureAwait(true);

            response.Status.ShouldBe(HttpStatusCode.Forbidden);
            response.Code().ShouldBe(CommerceErrorCodes.Forbidden);
            fake.Recorder.For("GetCurrentLicense").Count.ShouldBe(1);
        }
        finally
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromMinutes(3));
            await stack.Licensing.StartAsync(cleanup.Token).ConfigureAwait(true);
        }
    }

    /// <summary>Any confirmation failure after a successful Orders reread fails the whole response as 503.</summary>
    /// <returns>The confirmation-forbidden assertion task.</returns>
    [Fact]
    public async Task ConfirmationForbiddenThroughRealYarpFailsWholeResponseAs503()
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
        var desired = await CommerceFlow.DesiredRevisionAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);

        await stack.Licensing.StopAsync(cancellationToken).ConfigureAwait(true);
        try
        {
            await using var fake = await FakeLicensingServer.StartAsync(
                stack.LicensingBind,
                new FakeCommerceScript()
                    .License(
                        checkout.OrderId.ToString("D"),
                        desired,
                        LicenseReply.Error(StatusCode.NotFound, CommerceErrorCodes.NotFound))
                    .License(
                        checkout.OrderId.ToString("D"),
                        desired,
                        LicenseReply.Error(StatusCode.PermissionDenied, CommerceErrorCodes.Forbidden)),
                cancellationToken).ConfigureAwait(true);
            var response = await customer.GetAsync(
                "/v1/commerce/orders/" + checkout.OrderId.ToString("D"),
                customerToken,
                cancellationToken).ConfigureAwait(true);

            response.Status.ShouldBe(HttpStatusCode.ServiceUnavailable);
            response.Code().ShouldBe(CommerceErrorCodes.DependencyUnavailable);
            fake.Recorder.For("GetCurrentLicense").Count.ShouldBe(2);
        }
        finally
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromMinutes(3));
            await stack.Licensing.StartAsync(cleanup.Token).ConfigureAwait(true);
        }
    }
}
