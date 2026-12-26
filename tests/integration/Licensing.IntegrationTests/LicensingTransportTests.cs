using Shouldly;
using Xunit;
using LicensingHostApi = Teck.Cloud.Commerce.Licensing.Host.LicensingHost;

namespace Licensing.IntegrationTests;

/// <summary>Checks production host configuration before any network service is started.</summary>
public sealed class LicensingTransportTests
{
    /// <summary>Rejects unknown or out-of-environment Commerce transport independently of identity transport.</summary>
    /// <param name="environment">The service's environment.</param>
    /// <param name="transport">The Commerce transport selection.</param>
    [Theory]
    [InlineData("Staging", "IsolatedDevelopment")]
    [InlineData("Testing", "Cleartext")]
    public void LicensingCommerceTransportIsValidated(string environment, string transport)
    {
        var error = Should.Throw<InvalidOperationException>(() => LicensingHostApi.Build(Arguments(environment, transport)));
        error.Message.ShouldContain("Commerce:ServiceTransport");
    }

    /// <summary>Cleartext HTTP/2 requires an explicit, literal loopback listener with a matching scheme.</summary>
    /// <param name="listener">The supplied listener URI.</param>
    /// <param name="cleartext">Whether the listener expects cleartext.</param>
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
    public void LicensingCleartextListenerRequiresExplicitLoopbackProfile(string? listener, bool cleartext)
    {
        var error = Should.Throw<InvalidOperationException>(() => LicensingHostApi.Build(Arguments(listener: listener, cleartext: cleartext)));
        error.Message.ShouldMatch("ListenUrl|CleartextHttp2|cleartext Licensing gRPC listener");
    }

    /// <summary>Identity transport cannot authorize sending Orders workload credentials over HTTP.</summary>
    [Fact]
    public void LicensingOutboundCredentialsRejectCleartextUnderHttpsCommerceTransport()
    {
        var error = Should.Throw<InvalidOperationException>(() => LicensingHostApi.Build(
            Arguments(transport: "Https", listener: "https://127.0.0.1:15081", cleartext: false)));
        error.Message.ShouldContain("CommerceOrders:GrpcAddress");
    }

    /// <summary>An explicitly configured private socket cannot be combined with alternate endpoints.</summary>
    /// <param name="argument">The competing Kestrel setting.</param>
    [Theory]
    [InlineData("--Kestrel:Endpoints:Alternate:Url=https://127.0.0.1:15082")]
    [InlineData("--preferHostingUrls=true")]
    public void LicensingRejectsCompetingPrivateListenerConfiguration(string argument)
    {
        var keys = new CommerceKeyRing();
        var failure = Should.Throw<InvalidOperationException>(() => LicensingHostApi.Build(
        [
            .. Arguments(),
            LicensingHarness.Arg("CommerceLicensing:ActiveKeyId", keys.K1.KeyId),
            .. keys.Initial().Select(entry => LicensingHarness.Arg(entry.Key, entry.Value)),
            argument,
        ]));
        failure.Message.ShouldContain("CommerceLicensing:Grpc:ListenUrl", Case.Sensitive);
    }

    private static string[] Arguments(
        string environment = "Testing",
        string transport = "IsolatedDevelopment",
        string? listener = "http://127.0.0.1:15081",
        bool cleartext = true)
    {
        var identity = new Uri("http://127.0.0.1:1/");
        var issuer = new Uri(identity, "realms/teck-local");
        var tokenEndpoint = new Uri(identity, "realms/teck-local/protocol/openid-connect/token");
        return
        [
            .. LicensingHarness.CommonArguments("Host=127.0.0.1;Port=1;Database=licensing", "amqp://127.0.0.1:1/", "127.0.0.1:1", "transport-test"),
            LicensingHarness.Arg("environment", environment),
            LicensingHarness.Arg("Commerce:ServiceTransport", transport),
            "--CommerceOrders:GrpcAddress=http://127.0.0.1:15080",
            LicensingHarness.Arg("CommerceLicensing:Grpc:ListenUrl", listener ?? string.Empty),
            LicensingHarness.Arg("CommerceLicensing:Grpc:CleartextHttp2", cleartext ? "true" : "false"),
            .. LicensingHarness.IdentityArguments(identity, issuer, tokenEndpoint, "transport-test"),
        ];
    }
}
