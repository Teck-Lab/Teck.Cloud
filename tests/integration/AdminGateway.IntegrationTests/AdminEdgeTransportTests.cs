using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Teck.Cloud.Commerce.Gateway.Composition;
using Xunit;
using AdminGatewayHostApi = Teck.Cloud.Commerce.AdminGateway.Host.AdminGatewayHost;

namespace AdminGateway.IntegrationTests;

#pragma warning disable MA0004, VSTHRD111 // xUnit test methods preserve the test context.
#pragma warning disable CA1707 // Keep the requested AdminGateway migration-ledger test names.

/// <summary>Exercises the Admin edge transport profiles and real Kestrel listener admission.</summary>
public sealed class AdminEdgeTransportTests
{
    /// <summary>Validated HTTPS and the isolated literal-loopback cleartext profile are accepted.</summary>
    /// <param name="environment">Host environment under test.</param>
    /// <param name="transport">Configured transport name; null selects the HTTPS default.</param>
    /// <param name="address">Configured Orders HTTP address.</param>
    [Theory]
    [InlineData("Production", null, "https://orders.internal.example")]
    [InlineData("Production", "Https", "https://orders.internal.example:8443")]
    [InlineData("Staging", "AmbientMesh", "https://orders.internal.example")]
    [InlineData("Testing", "IsolatedDevelopment", "http://127.0.0.1:15080")]
    [InlineData("Development", "IsolatedDevelopment", "http://[::1]:15080")]
    [InlineData("Testing", "IsolatedDevelopment", "https://orders.internal.example")]
    public void GatewayOptionsAcceptsValidatedProfiles_AdminGateway(string environment, string? transport, string address)
    {
        var options = CommerceGatewayOptions.Load(
            TransportConfiguration(transport, address),
            new TestHostEnvironment(environment));

        options.OrdersHttpAddress.ShouldBe(new Uri(address));
        options.Transport.ShouldBe(
            transport is null
                ? SharedKernel.Infrastructure.Auth.IdentityTransport.Https
                : Enum.Parse<SharedKernel.Infrastructure.Auth.IdentityTransport>(transport, ignoreCase: true));
    }

    /// <summary>Cleartext off loopback, DNS aliases, missing ports, disallowed environments and unknown values fail startup.</summary>
    /// <param name="environment">Host environment under test.</param>
    /// <param name="transport">Configured transport name; null selects the HTTPS default.</param>
    /// <param name="address">Configured Orders HTTP address.</param>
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
    public void GatewayOptionsRejectsUnsafeProfiles_AdminGateway(string environment, string? transport, string? address)
    {
        _ = Should.Throw<InvalidOperationException>(() =>
            _ = CommerceGatewayOptions.Load(
                TransportConfiguration(transport, address),
                new TestHostEnvironment(environment)));
    }

    /// <summary>A real edge host refuses unsafe transport composition before any listener starts.</summary>
    /// <param name="environment">Host environment under test.</param>
    /// <param name="transport">Configured transport name.</param>
    /// <param name="address">Configured Orders HTTP address.</param>
    [Theory]
    [InlineData("Production", "IsolatedDevelopment", "http://127.0.0.1:15080")]
    [InlineData("Testing", "Https", "http://127.0.0.1:15080")]
    [InlineData("Testing", "AmbientMesh", "http://127.0.0.1:15080")]
    [InlineData("Testing", "IsolatedDevelopment", "http://localhost:15080")]
    [InlineData("Testing", "IsolatedDevelopment", "http://127.0.0.1")]
    public void AdminHostRejectsUnsafeTransportDuringComposition_AdminGateway(string environment, string transport, string address)
    {
        _ = Should.Throw<InvalidOperationException>(() =>
            _ = AdminGatewayHostApi.Build(AdminEdgeHarness.HostArguments(environment, transport, address)));
    }

    /// <summary>The isolated downstream profile does not allow cleartext edge ingress.</summary>
    /// <returns>The startup rejection assertion task.</returns>
    [Fact]
    public async Task AdminEdgeRejectsCleartextIngressInIsolatedProfile()
    {
        var arguments = AdminEdgeHarness.HostArguments("Testing", "IsolatedDevelopment", "http://127.0.0.1:15080");
        arguments[1] = "--urls=http://127.0.0.1:0";
        await using var application = AdminGatewayHostApi.Build(arguments);
        var cancellationToken = TestContext.Current.CancellationToken;
        var error = await Should.ThrowAsync<InvalidOperationException>(
            () => application.StartAsync(cancellationToken)).ConfigureAwait(true);
        error.Message.ShouldContain("absolute HTTPS origins", Case.Sensitive);
    }

    /// <summary>Effective Kestrel listeners must match the single public HTTPS boundary.</summary>
    /// <param name="alternateHttps">Whether to configure two HTTPS listeners rather than one cleartext listener.</param>
    /// <returns>The startup rejection assertion task.</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AdminEdgeRejectsDisallowedEffectiveBindings(bool alternateHttps)
    {
        var arguments = AdminEdgeHarness.HostArguments("Testing", "IsolatedDevelopment", "http://127.0.0.1:15080");
        var application = AdminGatewayHostApi.Build(arguments, builder =>
        {
            CommerceEdgeTls.Configure(builder);
            _ = builder.WebHost.ConfigureKestrel(options =>
            {
                if (alternateHttps)
                {
                    options.Listen(IPAddress.Loopback, 0, static listen => _ = listen.UseHttps());
                    options.Listen(IPAddress.Loopback, 0, static listen => _ = listen.UseHttps());
                }
                else
                {
                    options.Listen(IPAddress.Loopback, 0);
                }
            });
        });
        await using var applicationLifetime = application.ConfigureAwait(true);
        var ct = TestContext.Current.CancellationToken;
        var error = await Should.ThrowAsync<InvalidOperationException>(() => application.StartAsync(ct)).ConfigureAwait(true);
        error.Message.ShouldContain(alternateHttps ? "exactly one effective HTTPS listener" : "absolute HTTPS origins", Case.Sensitive);
    }

    /// <summary>A real edge host composes the accepted Testing isolated literal-loopback profile.</summary>
    /// <returns>The composition assertion task.</returns>
    [Fact]
    public async Task AdminHostComposesAcceptedIsolatedLoopbackProfile_AdminGateway()
    {
        var address = new Uri("http://127.0.0.1:1");
        var application = AdminGatewayHostApi.Build(AdminEdgeHarness.HostArguments("Testing", "IsolatedDevelopment", address.AbsoluteUri));
        try
        {
            application.Services.GetRequiredService<CommerceGatewayOptions>().OrdersHttpAddress.ShouldBe(address);
        }
        finally
        {
            await application.DisposeAsync().ConfigureAwait(true);
        }
    }

    /// <summary>Rejecting cleartext listener settings on reload does not reopen or replace the TLS socket.</summary>
    /// <returns>The live listener assertion task.</returns>
    [Fact]
    public async Task AdminEdgeKeepsValidatedHttpsListenerAfterInvalidReload()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var identity = await AdminIdentityStub.StartAsync(ct);
        await using var edge = await AdminEdgeHarness.StartAsync(identity, ct, namedListener: true);
        var token = identity.StaffToken();
        var path = $"/v1/admin/commerce/tenants/{Guid.NewGuid():D}/orders";
        await AssertNamedRouteAsync();

        edge.Configuration["urls"] = "http://127.0.0.1:0";
        edge.Reload(AdminEdgeHarness.ListenerKey, "http://127.0.0.1:0");
        await AssertNamedRouteAsync();
        edge.EffectiveAddress.ShouldBe(edge.Address);
        identity.Exchanges.Count.ShouldBe(2);
        edge.Requests.Count.ShouldBe(2);

        async Task AssertNamedRouteAsync()
        {
            using var request = AdminEdgeHarness.Request(HttpMethod.Get, path, token);
            request.Headers.Host = CommerceEdgeTls.LoopbackHost;
            request.Headers.ConnectionClose = true;
            using var response = await edge.Client.SendAsync(request, ct);
            response.StatusCode.ShouldBe(HttpStatusCode.OK);
        }
    }

    private static IConfiguration TransportConfiguration(string? transport, string? address)
    {
        var values = new Dictionary<string, string?>(StringComparer.Ordinal);
        if (transport is not null)
        {
            values["Commerce:ServiceTransport"] = transport;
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
        public string ApplicationName { get; set; } = "AdminGateway.IntegrationTests";

        /// <inheritdoc/>
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;

        /// <inheritdoc/>
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
