using Grpc.Core;
using Microsoft.AspNetCore.Http;
using Shouldly;
using Xunit;

namespace Commerce.IntegrationTests.Gateway;

/// <summary>Failure mapping of the real customer gateway HTTP pipeline.</summary>
public sealed partial class CustomerGatewayMatrixTests
{
    /// <summary>The single same-binding Orders reread preserves an ordinary 403 without confirmation.</summary>
    /// <param name="surface">Customer HTTP surface under test.</param>
    /// <param name="failure">Reread failure mode.</param>
    /// <returns>The verification task.</returns>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when <paramref name="failure"/> is not a defined reread failure.</exception>
    [Theory]
    [InlineData(GatewaySurface.Detail, OrdersRereadFailure.Forbidden)]
    [InlineData(GatewaySurface.List, OrdersRereadFailure.Forbidden)]
    [InlineData(GatewaySurface.Replay, OrdersRereadFailure.Forbidden)]
    public async Task OrdersRereadFailureKeepsOrdinaryMappingWithoutConfirmation(GatewaySurface surface, OrdersRereadFailure failure)
    {
        var cancellation = TestContext.Current.CancellationToken;
        var token = await CustomerTokenAsync(cancellation).ConfigureAwait(true);
        var rereadReply = failure switch
        {
            OrdersRereadFailure.Forbidden => CustomerOrderReply.Problem(StatusCodes.Status403Forbidden, "forbidden"),
            OrdersRereadFailure.NotFound => CustomerOrderReply.Problem(StatusCodes.Status404NotFound, "not_found"),
            OrdersRereadFailure.Transport => CustomerOrderReply.Problem(StatusCodes.Status503ServiceUnavailable, "dependency_unavailable"),
            _ => throw new ArgumentOutOfRangeException(nameof(failure)),
        };
        var script = ActiveScript(surface)
            .License(OrderAKey, CommerceFixtures.InitialDesiredRevision, LicenseReply.Error(StatusCode.NotFound, "not_found"))
            .Order(OrderAKey, rereadReply);
        await using var harness = await GatewayHarness.StartAsync(script, _keycloak, cancellation).ConfigureAwait(true);
        using var response = await SendAsync(harness, surface, token, cancellation).ConfigureAwait(true);

        switch (failure)
        {
            case OrdersRereadFailure.Forbidden:
                response.ShouldBeProblem(StatusCodes.Status403Forbidden, "forbidden");
                break;
            case OrdersRereadFailure.NotFound:
                response.ShouldBeProblem(StatusCodes.Status404NotFound, "not_found");
                break;
            case OrdersRereadFailure.Transport:
                response.ShouldBeProblem(StatusCodes.Status503ServiceUnavailable, "dependency_unavailable");
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(failure));
        }

        response.ShouldNotContainOrderProjection(CommerceFixtures.OrderA, CommerceFixtures.OrderB);
        var licensing = LicensingCallsFor(harness, CommerceFixtures.OrderA);
        licensing.Length.ShouldBe(1);
        licensing[0].DesiredRevision.ShouldBe(CommerceFixtures.InitialDesiredRevision);
        harness.Recorder.Count("GetCustomerOrder", CommerceFixtures.OrderA).ShouldBe(surface == GatewaySurface.Detail ? 2 : 1);
        harness.Recorder.For("CreateOrder").Count.ShouldBe(surface == GatewaySurface.Replay ? 1 : 0);
    }
}
