using Commerce.IntegrationTests.Infrastructure;
using Xunit;

namespace Commerce.IntegrationTests.Gateway;

/// <summary>Real HTTP customer gateway regression over controllable HTTP/2 Orders and Licensing replies.</summary>
/// <param name="keycloak">Shared isolated Keycloak fixture for authenticated customer principals.</param>
[Collection(CommerceIntegrationSuite.Name)]
public sealed partial class CustomerGatewayMatrixTests(CommerceKeycloakFixture keycloak)
{
    private readonly CommerceKeycloakFixture _keycloak = keycloak;

    private static string OrderAKey => CommerceFixtures.OrderA.ToString("D");

    private static string OrderBKey => CommerceFixtures.OrderB.ToString("D");

    private static FakeCommerceScript ActiveScript(GatewaySurface surface)
    {
        var script = new FakeCommerceScript();
        switch (surface)
        {
            case GatewaySurface.Detail:
                _ = script.Order(OrderAKey, CustomerOrderReply.Ok(ActiveA()));
                break;
            case GatewaySurface.List:
                _ = script.Page(ListOrdersReply.Ok(
                    [ActiveA(CommerceFixtures.ListOrderRevision), ActiveB(CommerceFixtures.ListOrderRevision)],
                    CommerceFixtures.Cursor));
                _ = script.License(OrderBKey, CommerceFixtures.InitialDesiredRevision, LicenseReply.Ok(CommerceFixtures.Envelope()));
                break;
            case GatewaySurface.Replay:
                _ = script.Create(CreateOrderReply.Ok(ActiveA(), hasCheckoutUrl: false, checkoutUrl: null));
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(surface));
        }

        return script;
    }

    private static CustomerOrderFixture ActiveA(
        uint revision = CommerceFixtures.PublicOrderRevision,
        uint? desiredRevision = CommerceFixtures.InitialDesiredRevision,
        DateTimeOffset? updatedAt = null) =>
        CommerceFixtures.ActiveOrder(CommerceFixtures.OrderA, CommerceFixtures.SubscriptionA, updatedAt ?? CommerceFixtures.AUpdatedAt, revision, desiredRevision);

    private static CustomerOrderFixture ActiveB(
        uint revision = CommerceFixtures.ListOrderRevision,
        uint? desiredRevision = CommerceFixtures.InitialDesiredRevision,
        DateTimeOffset? updatedAt = null) =>
        CommerceFixtures.ActiveOrder(CommerceFixtures.OrderB, CommerceFixtures.SubscriptionB, updatedAt ?? CommerceFixtures.BUpdatedAt, revision, desiredRevision);

    private static RecordedCommerceCall[] LicensingCallsFor(GatewayHarness harness, Guid orderId)
    {
        var calls = harness.Recorder.For("GetCurrentLicense");
        return [.. calls.Where(call => string.Equals(call.OrderId, orderId.ToString("D"), StringComparison.Ordinal))];
    }

    private static async Task<CommerceHttpResponse> SendAsync(
        GatewayHarness harness,
        GatewaySurface surface,
        string token,
        CancellationToken cancellationToken,
        Action<HttpRequestMessage>? customize = null)
    {
        var message = await harness.SendAsync(surface, token, cancellationToken, customize: customize).ConfigureAwait(false);
        return await CommerceHttpResponse.ReadAsync(message, cancellationToken).ConfigureAwait(false);
    }

    private async Task<string> CustomerTokenAsync(CancellationToken cancellationToken) =>
        (await _keycloak.CustomerTokenAsync(_keycloak.CustomerA, cancellationToken).ConfigureAwait(false)).AccessToken;
}
