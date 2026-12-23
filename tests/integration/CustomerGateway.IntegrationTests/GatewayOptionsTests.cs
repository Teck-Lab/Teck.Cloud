using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using SharedKernel.Infrastructure.Auth;
using Shouldly;
using Teck.Cloud.Commerce.Gateway.Composition;
using Xunit;

namespace CustomerGateway.IntegrationTests;

#pragma warning disable CA1707 // Keep the requested suite-qualified migration witness names.

/// <summary>Proves the independently validated Orders HTTP transport settings.</summary>
public sealed class GatewayOptionsTests
{
    /// <summary>Accepts protected destinations and explicit isolated loopback destinations.</summary>
    /// <param name="environment">The host environment.</param>
    /// <param name="transport">The configured transport, or null for the default.</param>
    /// <param name="address">The configured Orders HTTP address.</param>
    [Theory]
    [InlineData("Production", null, "https://orders.internal.example")]
    [InlineData("Production", "Https", "https://orders.internal.example:8443")]
    [InlineData("Staging", "AmbientMesh", "https://orders.internal.example")]
    [InlineData("Testing", "IsolatedDevelopment", "http://127.0.0.1:15080")]
    [InlineData("Development", "IsolatedDevelopment", "http://[::1]:15080")]
    [InlineData("Testing", "IsolatedDevelopment", "https://orders.internal.example")]
    public void GatewayOptionsAcceptsValidatedProfiles_CustomerGateway(string environment, string? transport, string address)
    {
        var options = CommerceGatewayOptions.Load(TransportConfiguration(transport, address), new TestHostEnvironment(environment));

        options.OrdersHttpAddress.ShouldBe(new Uri(address));
        options.Transport.ShouldBe(transport is null ? IdentityTransport.Https : Enum.Parse<IdentityTransport>(transport, ignoreCase: true));
    }

    /// <summary>Rejects unsafe or invalid Orders HTTP origins before the host opens a listener.</summary>
    /// <param name="environment">The host environment.</param>
    /// <param name="transport">The configured transport, or null for the default.</param>
    /// <param name="address">The configured Orders HTTP address.</param>
    [Theory]
    [InlineData("Testing", "Https", "http://127.0.0.1:15080")]
    [InlineData("Testing", "AmbientMesh", "http://127.0.0.1:15080")]
    [InlineData("Production", "IsolatedDevelopment", "http://127.0.0.1:15080")]
    [InlineData("Staging", "IsolatedDevelopment", "http://127.0.0.1:15080")]
    [InlineData("Production", "IsolatedDevelopment", "https://orders.internal.example")]
    [InlineData("Testing", "IsolatedDevelopment", "http://localhost:15080")]
    [InlineData("Testing", "IsolatedDevelopment", "http://orders.internal.example:15080")]
    [InlineData("Testing", "IsolatedDevelopment", "http://0.0.0.0:15080")]
    [InlineData("Testing", "IsolatedDevelopment", "http://127.0.0.2:15080")]
    [InlineData("Testing", "IsolatedDevelopment", "http://127.0.0.1")]
    [InlineData("Testing", "IsolatedDevelopment", "http://[::1]")]
    [InlineData("Testing", "IsolatedDevelopment", "https://user@127.0.0.1:15080")]
    [InlineData("Testing", "IsolatedDevelopment", "https://127.0.0.1:15080/path")]
    [InlineData("Testing", "IsolatedDevelopment", "https://127.0.0.1:15080?query=1")]
    [InlineData("Testing", "IsolatedDevelopment", "https://127.0.0.1:15080#fragment")]
    [InlineData("Testing", "IsolatedDevelopment", "ftp://127.0.0.1:15080")]
    [InlineData("Testing", "Cleartext", "https://orders.internal.example")]
    [InlineData("Production", null, null)]
    public void GatewayOptionsRejectsUnsafeProfiles_CustomerGateway(string environment, string? transport, string? address)
    {
        _ = Should.Throw<InvalidOperationException>(() => _ = CommerceGatewayOptions.Load(
            TransportConfiguration(transport, address), new TestHostEnvironment(environment)));
    }

    private static IConfiguration TransportConfiguration(string? transport, string? address)
    {
        var values = new Dictionary<string, string?>(StringComparer.Ordinal);
        if (transport is not null)
        {
            values["Commerce:Transport"] = transport;
        }

        if (address is not null)
        {
            values["Commerce:Orders:HttpAddress"] = address;
        }

        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }

    private sealed class TestHostEnvironment(string environmentName) : IHostEnvironment
    {
        /// <inheritdoc/>
        public string EnvironmentName { get; set; } = environmentName;

        /// <inheritdoc/>
        public string ApplicationName { get; set; } = "CustomerGateway.IntegrationTests";

        /// <inheritdoc/>
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;

        /// <inheritdoc/>
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
