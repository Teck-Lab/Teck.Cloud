using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text.Json;
using Commerce.IntegrationTests.Infrastructure;
using Docker.DotNet;
using DotNet.Testcontainers.Configurations;
using Shouldly;
using Teck.Cloud.Commerce.Contracts;
using Xunit;

namespace Commerce.IntegrationTests.Tests;

/// <summary>Proves that independent stacks keep their routing, listeners and containers isolated across restarts.</summary>
/// <param name="keycloak">The shared, caller-owned identity provider.</param>
[Collection(CommerceIntegrationSuite.Name)]
public sealed class CommerceListenerLifecycleTests(CommerceKeycloakFixture keycloak)
{
    /// <summary>Two fresh stacks route independently; one can restart and release its resources without disrupting the other.</summary>
    /// <returns>The lifecycle assertion task.</returns>
    [Fact]
    public async Task ConcurrentStacksKeepTheirRoutesThroughRestartAndReleaseOnlyTheirOwnResources()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var stacks = new StackPair(keycloak);
        try
        {
            await stacks.StartAsync(cancellationToken).ConfigureAwait(true);
            await ExerciseLifecycleAsync(stacks.First, stacks.Second, cancellationToken).ConfigureAwait(true);
        }
        finally
        {
            await stacks.DisposeAsync().ConfigureAwait(true);
        }
    }

    private static async Task AssertRunningContainersAsync(DockerClient docker, IEnumerable<string> ids, CancellationToken cancellationToken)
    {
        foreach (var id in ids)
        {
            var container = await docker.Containers.InspectContainerAsync(id, cancellationToken).ConfigureAwait(true);
            container.ID.ShouldBe(id);
            container.State.ShouldNotBeNull().Running.ShouldBeTrue($"fixture container {id} should still be running");
        }
    }

    private static async Task AssertRemovedContainersAsync(DockerClient docker, IEnumerable<string> ids, CancellationToken cancellationToken)
    {
        foreach (var id in ids)
        {
            var failure = await Should.ThrowAsync<DockerContainerNotFoundException>(
                () => docker.Containers.InspectContainerAsync(id, cancellationToken)).ConfigureAwait(true);
            failure.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        }
    }

    private static async Task AssertRefusedAsync(Uri address, CancellationToken cancellationToken)
    {
        using var client = new TcpClient();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(3));
        var failure = await Should.ThrowAsync<SocketException>(
            () => client.ConnectAsync(IPAddress.Loopback, address.Port, deadline.Token).AsTask()).ConfigureAwait(true);
        failure.SocketErrorCode.ShouldBe(SocketError.ConnectionRefused, $"{address} should not accept TCP after fixture disposal");
    }

    private static async Task AssertOrdersUnavailableAsync(HttpClient direct, Uri address, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(address, "/openapi/orders-v1.json"));
        _ = await Should.ThrowAsync<HttpRequestException>(async () =>
        {
            using var response = await direct.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(true);
        }).ConfigureAwait(true);
    }

    private static async Task AssertCrossStackDenialAsync(
        CommerceHttp customer, CommerceHttp staff, Access access, Guid foreignOrder, CancellationToken cancellationToken)
    {
        var customerResponse = await customer.GetAsync(
            "/v1/commerce/orders/" + foreignOrder.ToString("D"), access.CustomerToken, cancellationToken).ConfigureAwait(true);
        var staffResponse = await staff.GetAsync(
            CommerceFlow.AdminPath(access.TenantId, foreignOrder), access.StaffToken, cancellationToken).ConfigureAwait(true);
        foreach (var response in new[] { customerResponse, staffResponse })
        {
            response.Status.ShouldBe(HttpStatusCode.NotFound);
            response.Code().ShouldBe(CommerceErrorCodes.NotFound);
        }
    }

    private static async Task AssertAdminListsIsolatedAsync(
        (CommerceHttp Staff, Guid OrderId) first,
        (CommerceHttp Staff, Guid OrderId) second,
        Access access,
        CancellationToken cancellationToken)
    {
        await AssertAdminListIsolationAsync(first.Staff, access, first.OrderId, second.OrderId, cancellationToken).ConfigureAwait(true);
        await AssertAdminListIsolationAsync(second.Staff, access, second.OrderId, first.OrderId, cancellationToken).ConfigureAwait(true);
    }

    private static async Task AssertAdminListIsolationAsync(
        CommerceHttp staff, Access access, Guid ownOrder, Guid peerOrder, CancellationToken cancellationToken)
    {
        var response = await staff.GetAsync(
            "/v1/admin/commerce/tenants/" + access.TenantId.ToString("D") + "/orders?limit=1",
            access.StaffToken,
            cancellationToken).ConfigureAwait(true);
        response.Status.ShouldBe(HttpStatusCode.OK, response.Body);
        var page = response.Json().AsObject();
        var orderId = page["items"]!.AsArray().ShouldHaveSingleItem()!["orderId"]!.GetValue<Guid>();
        orderId.ShouldBe(ownOrder);
        orderId.ShouldNotBe(peerOrder);
        page["nextCursor"].ShouldBeNull();
    }

    private static async Task<string> AssertActiveAsync(
        CommerceHttp customer, CommerceHttp staff, Access access, Checkout checkout, CancellationToken cancellationToken)
    {
        var order = await CommerceFlow.CustomerOrderAsync(customer, access.CustomerToken, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        order["status"]!.GetValue<string>().ShouldBe("active");
        order["orderId"]!.GetValue<string>().ShouldBe(checkout.OrderId.ToString("D"));
        order["subscriptionId"]!.GetValue<string>().ShouldBe(checkout.SubscriptionId.ToString("D"));
        order["tier"]!.GetValue<string>().ShouldBe("shared");
        order["license"]!["revision"]!.GetValue<uint>().ShouldBeGreaterThan(0u);
        var grant = order["license"]!["document"]!.GetValue<string>();
        grant.ShouldNotBeNullOrWhiteSpace();

        var staffOrder = await CommerceFlow.AdminOrderAsync(
            staff, access.StaffToken, access.TenantId, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        staffOrder["orderId"]!.GetValue<string>().ShouldBe(checkout.OrderId.ToString("D"));
        staffOrder["status"]!.GetValue<string>().ShouldBe("active");
        staffOrder["tier"]!.GetValue<string>().ShouldBe("shared");
        staffOrder["fulfillment"]!["status"]!.GetValue<string>().ShouldBe("ready");
        staffOrder["license"].ShouldBeNull();
        return grant;
    }

    private static string[] CaptureContainerIds(CommerceStack stack) => [.. stack.Postgres.ContainerIds, stack.Rabbit.ContainerId, stack.Redis.ContainerId];

    private static void AssertDistinctAddresses(Addresses first, Addresses second)
    {
        first.AssertSchemes();
        second.AssertSchemes();
        var addresses = first.All.Concat(second.All).ToArray();
        addresses.Select(static address => address.Port).Distinct().Count().ShouldBe(addresses.Length);
    }

    private static string[] AssertDistinctContainerIds(string[] first, string[] second)
    {
        first.ShouldNotBeEmpty();
        second.ShouldNotBeEmpty();
        var ids = first.Concat(second).ToArray();
        ids.ShouldAllBe(static id => !string.IsNullOrWhiteSpace(id));
        ids.Distinct(StringComparer.Ordinal).Count().ShouldBe(ids.Length);
        return ids;
    }

    private static async Task AssertReleaseAsync(
        CommerceStack stack, Addresses addresses, DockerClient docker, string[] removedIds, string[] survivingIds, CancellationToken cancellationToken)
    {
        await stack.DisposeAsync().ConfigureAwait(true);
        foreach (var address in addresses.All)
        {
            await AssertRefusedAsync(address, cancellationToken).ConfigureAwait(true);
        }

        await AssertRemovedContainersAsync(docker, removedIds, cancellationToken).ConfigureAwait(true);
        await AssertRunningContainersAsync(docker, survivingIds, cancellationToken).ConfigureAwait(true);
    }

    private async Task ExerciseLifecycleAsync(CommerceStack first, CommerceStack second, CancellationToken cancellationToken)
    {
        var a = Addresses.Read(first);
        var b = Addresses.Read(second);
        AssertDistinctAddresses(a, b);

        var aIds = CaptureContainerIds(first);
        var bIds = CaptureContainerIds(second);
        var ids = AssertDistinctContainerIds(aIds, bIds);
        using var docker = TestcontainersSettings.OS.DockerEndpointAuthConfig.GetDockerClientBuilder(Guid.Empty)
            .WithTimeout(TimeSpan.FromSeconds(15)).Build();
        await AssertRunningContainersAsync(docker, ids, cancellationToken).ConfigureAwait(true);

        var customerToken = (await keycloak.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true)).AccessToken;
        var staffToken = await keycloak.StaffTokenAsync(keycloak.StaffFull, cancellationToken).ConfigureAwait(true);

        // Both stacks use the same authorized identities, so denial proves data isolation, not a role or tenant mismatch.
        var access = new Access(keycloak.CustomerA.TenantId, customerToken, staffToken);
        using var aCustomer = new CommerceHttp(a.Customer);
        using var aStaff = new CommerceHttp(a.Staff);
        using var bCustomer = new CommerceHttp(b.Customer);
        using var bStaff = new CommerceHttp(b.Staff);
        var aOrder = await CommerceFlow.ActivateAsync(first, aCustomer, aStaff, keycloak.CustomerA, customerToken, staffToken, "shared", [], cancellationToken).ConfigureAwait(true);
        var bOrder = await CommerceFlow.ActivateAsync(second, bCustomer, bStaff, keycloak.CustomerA, customerToken, staffToken, "shared", [], cancellationToken).ConfigureAwait(true);
        aOrder.OrderId.ShouldNotBe(bOrder.OrderId);
        var aGrant = await AssertActiveAsync(aCustomer, aStaff, access, aOrder, cancellationToken).ConfigureAwait(true);
        var bGrant = await AssertActiveAsync(bCustomer, bStaff, access, bOrder, cancellationToken).ConfigureAwait(true);
        string.Equals(aGrant, bGrant, StringComparison.Ordinal).ShouldBeFalse();
        await AssertCrossStackDenialAsync(aCustomer, aStaff, access, bOrder.OrderId, cancellationToken).ConfigureAwait(true);
        await AssertCrossStackDenialAsync(bCustomer, bStaff, access, aOrder.OrderId, cancellationToken).ConfigureAwait(true);
        await AssertAdminListsIsolatedAsync((aStaff, aOrder.OrderId), (bStaff, bOrder.OrderId), access, cancellationToken).ConfigureAwait(true);

        using var handler = new HttpClientHandler
        {
            AllowAutoRedirect = false,
            CheckCertificateRevocationList = true,
            UseProxy = false,
        };
        using var direct = new HttpClient(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(10) };
        await a.AssertDocumentsAsync(direct, cancellationToken).ConfigureAwait(true);
        await b.AssertDocumentsAsync(direct, cancellationToken).ConfigureAwait(true);
        await first.StopOrdersAsync(cancellationToken).ConfigureAwait(true);
        await AssertOrdersUnavailableAsync(direct, a.OrdersHttp, cancellationToken).ConfigureAwait(true);
        await b.AssertDocumentsAsync(direct, cancellationToken).ConfigureAwait(true);
        (await AssertActiveAsync(bCustomer, bStaff, access, bOrder, cancellationToken).ConfigureAwait(true)).ShouldBe(bGrant);

        await first.StartOrdersAsync(cancellationToken).ConfigureAwait(true);
        await first.Licensing.RestartAsync(cancellationToken).ConfigureAwait(true);
        Addresses.Read(first).ShouldBe(a);
        await a.AssertDocumentsAsync(direct, cancellationToken).ConfigureAwait(true);
        (await AssertActiveAsync(aCustomer, aStaff, access, aOrder, cancellationToken).ConfigureAwait(true)).ShouldBe(aGrant);

        await AssertReleaseAsync(first, a, docker, aIds, bIds, cancellationToken).ConfigureAwait(true);
        await b.AssertDocumentsAsync(direct, cancellationToken).ConfigureAwait(true);
        (await AssertActiveAsync(bCustomer, bStaff, access, bOrder, cancellationToken).ConfigureAwait(true)).ShouldBe(bGrant);
    }

    private sealed record Access(Guid TenantId, string CustomerToken, string StaffToken);

    private sealed class StackPair(CommerceKeycloakFixture identity) : IAsyncDisposable
    {
        private CommerceStack? _first;
        private CommerceStack? _second;

        internal CommerceStack First => _first!;

        internal CommerceStack Second => _second!;

        /// <inheritdoc/>
        public ValueTask DisposeAsync() => CommerceFixtureCleanup.DisposeAsync(_first, _second);

        internal async Task StartAsync(CancellationToken cancellationToken)
        {
            try
            {
                await Task.WhenAll(StartFirstAsync(cancellationToken), StartSecondAsync(cancellationToken)).ConfigureAwait(true);
            }
            catch (Exception failure)
            {
                // WhenAll has settled both: a successful peer still belongs to this test.
                await CommerceFixtureCleanup.AfterFailureAsync(failure, this).ConfigureAwait(true);
                throw;
            }
        }

        private async Task StartFirstAsync(CancellationToken cancellationToken) =>
            _first = await CommerceStack.StartAsync(identity, cancellationToken).ConfigureAwait(true);

        private async Task StartSecondAsync(CancellationToken cancellationToken) =>
            _second = await CommerceStack.StartAsync(identity, cancellationToken).ConfigureAwait(true);
    }

    private sealed record Addresses(Uri OrdersGrpc, Uri OrdersHttp, Uri Licensing, Uri Customer, Uri Staff, Uri Stripe)
    {
        internal Uri[] All => [OrdersGrpc, OrdersHttp, Licensing, Customer, Staff, Stripe];

        internal static Addresses Read(CommerceStack stack) => new(
            stack.OrdersAddress,
            stack.OrdersHttpAddress,
            stack.LicensingAddress,
            stack.CustomerGatewayAddress,
            stack.AdminGatewayAddress,
            stack.Stripe.BaseUrl);

        internal void AssertSchemes()
        {
            BoundLoopback.IsLoopback(Customer, Uri.UriSchemeHttps).ShouldBeTrue();
            BoundLoopback.IsLoopback(Staff, Uri.UriSchemeHttps).ShouldBeTrue();
            BoundLoopback.IsLoopback(OrdersGrpc, Uri.UriSchemeHttp).ShouldBeTrue();
            BoundLoopback.IsLoopback(OrdersHttp, Uri.UriSchemeHttp).ShouldBeTrue();
            BoundLoopback.IsLoopback(Licensing, Uri.UriSchemeHttp).ShouldBeTrue();
            BoundLoopback.IsLoopback(Stripe, Uri.UriSchemeHttp).ShouldBeTrue();
        }

        internal async Task AssertDocumentsAsync(HttpClient direct, CancellationToken cancellationToken)
        {
            await AssertDocumentAsync(direct, OrdersHttp, "orders-v1", HttpVersion.Version11, cancellationToken).ConfigureAwait(true);
            await AssertDocumentAsync(direct, Licensing, "licensing-v1", HttpVersion.Version20, cancellationToken).ConfigureAwait(true);
        }

        private static async Task AssertDocumentAsync(HttpClient direct, Uri address, string documentId, Version version, CancellationToken cancellationToken)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(address, $"/openapi/{documentId}.json"))
            {
                Version = version,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            using var response = await direct.SendAsync(request, cancellationToken).ConfigureAwait(true);
            response.StatusCode.ShouldBe(HttpStatusCode.OK);
            response.Version.ShouldBe(version);
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(true));
            document.RootElement.GetProperty("x-teck-document-id").GetString().ShouldBe(documentId);
        }
    }
}
