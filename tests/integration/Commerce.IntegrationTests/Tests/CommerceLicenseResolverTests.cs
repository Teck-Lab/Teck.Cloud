using System.Reflection;
using Commerce.IntegrationTests.Gateway;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using SharedKernel.Core.MultiTenancy;
using Shouldly;
using Teck.Cloud.Commerce.Contracts;
using Teck.Cloud.Commerce.Orders.Application.Orders.Responses;
using Teck.Cloud.Commerce.Orders.Domain.Common;
using Teck.Cloud.Commerce.Orders.Host.Http;
using Wolverine;
using Xunit;
using LicensingV2 = Teck.Cloud.Commerce.Licensing.V2;

namespace Commerce.IntegrationTests.Tests;

/// <summary>Direct coverage of the real Orders customer license resolver wire contract.</summary>
public sealed class CommerceLicenseResolverTests
{
    /// <summary>A successful response without an error trailer projects the license.</summary>
    /// <returns>The successful resolver assertion task.</returns>
    [Fact]
    public async Task SuccessfulResponseWithoutErrorTrailerProjectsLicense()
    {
        var result = await ResolveAsync(
            new ResolverReply(
                Response: new LicensingV2.GetCurrentLicenseResponse
                {
                    License = Envelope(),
                },
                Status: Status.DefaultSuccess,
                Trailers: [])).ConfigureAwait(true);

        IsError(result).ShouldBeFalse();
        var license = License(result);
        _ = license.ShouldNotBeNull();
        license.GetType().GetProperty("Document")!.GetValue(license)
            .ShouldBe(CommerceFixtures.LicenseDocument);
    }

    /// <summary>An OK response carrying any commerce error trailer fails closed.</summary>
    /// <returns>The trailered-success assertion task.</returns>
    [Fact]
    public async Task SuccessfulResponseWithErrorTrailerFailsClosed()
    {
        var result = await ResolveAsync(
            new ResolverReply(
                Response: new LicensingV2.GetCurrentLicenseResponse
                {
                    License = Envelope(),
                },
                Status: Status.DefaultSuccess,
                Trailers: [CommerceRpc.ErrorTrailer + "=" + CommerceErrorCodes.Forbidden])).ConfigureAwait(true);

        IsError(result).ShouldBeTrue();
        ErrorCode(result).ShouldBe(CommerceErrorCodes.DependencyUnavailable);
    }

    /// <summary>A scoped Licensing forbidden result stays forbidden instead of becoming dependency-unavailable.</summary>
    /// <returns>The forbidden resolver assertion task.</returns>
    [Fact]
    public async Task ScopedForbiddenResponsePreservesForbiddenMapping()
    {
        var result = await ResolveAsync(
            new ResolverReply(
                Response: null,
                Status: new Status(StatusCode.PermissionDenied, string.Empty),
                Trailers: [CommerceRpc.ErrorTrailer + "=" + CommerceErrorCodes.Forbidden])).ConfigureAwait(true);

        IsError(result).ShouldBeTrue();
        ErrorCode(result).ShouldBe(CommerceErrorCodes.Forbidden);
    }

    private static async Task<object> ResolveAsync(ResolverReply reply)
    {
        var operation = new OperationContext();
        operation.Initialize(DataScope.ForTenant(Guid.NewGuid().ToString("D")), "subject");
        var client = new LicensingV2.Licensing.LicensingClient(new StubCallInvoker(reply));
        var bus = DispatchProxy.Create<IMessageBus, ThrowingBusProxy>();
        var resolver = new CommerceLicenseResolver(client, bus, operation);
        var method = typeof(CommerceLicenseResolver).GetMethod(
            "ResolveAsync",
            BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("The resolver method was not found.");
        var task = (Task)method.Invoke(resolver, [ActiveOrder(), CancellationToken.None])!;
        await task.ConfigureAwait(true);
        return task.GetType().GetProperty("Result")!.GetValue(task)!;
    }

    private static LicensingV2.LicenseEnvelope Envelope()
    {
        var fixture = CommerceFixtures.Envelope();
        return new LicensingV2.LicenseEnvelope
        {
            Document = fixture.Document,
            KeyId = fixture.KeyId,
            Revision = fixture.Revision,
            ExpiresAt = Timestamp.FromDateTimeOffset(fixture.ExpiresAt),
        };
    }

    private static CustomerOrderDto ActiveOrder()
    {
        var now = DateTimeOffset.Parse("2026-12-08T00:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
        return new CustomerOrderDto(
            CommerceFixtures.OrderA,
            CommerceFixtures.SubscriptionA,
            Tier.Shared,
            [],
            new MoneyDto(1_000, "USD"),
            OrderStatus.Active,
            Revision: 2,
            CreatedAt: now,
            UpdatedAt: now,
            DesiredRevision: CommerceFixtures.InitialDesiredRevision);
    }

    private static bool IsError(object result) =>
        (bool)(result.GetType().GetProperty("IsError")?.GetValue(result)
            ?? throw new InvalidOperationException("The resolver result has no IsError."));

    private static string ErrorCode(object result)
    {
        var error = result.GetType().GetProperty("FirstError")?.GetValue(result)
            ?? throw new InvalidOperationException("The resolver result has no error.");
        return (string)(error.GetType().GetProperty("Code")?.GetValue(error)
            ?? throw new InvalidOperationException("The resolver error has no code."));
    }

    private static object? License(object result)
    {
        var value = result.GetType().GetProperty("Value")?.GetValue(result)
            ?? throw new InvalidOperationException("The resolver result has no value.");
        return value.GetType().GetProperty("License")?.GetValue(value);
    }

    private sealed record ResolverReply(
        LicensingV2.GetCurrentLicenseResponse? Response,
        Status Status,
        IReadOnlyList<string> Trailers);

    private sealed class StubCallInvoker(ResolverReply reply) : CallInvoker
    {
        public override AsyncUnaryCall<TResponse> AsyncUnaryCall<TRequest, TResponse>(
            Method<TRequest, TResponse> method,
            string? host,
            CallOptions options,
            TRequest request)
            where TRequest : class
            where TResponse : class
        {
            var trailers = new Metadata();
            foreach (var trailer in reply.Trailers)
            {
                var separator = trailer.IndexOf('=', StringComparison.Ordinal);
                trailers.Add(trailer[..separator], trailer[(separator + 1)..]);
            }

            var response = reply.Response is null
                ? Task.FromException<TResponse>(new RpcException(reply.Status, trailers))
                : Task.FromResult((TResponse)(object)reply.Response);
            return new AsyncUnaryCall<TResponse>(
                response,
                Task.FromResult(new Metadata()),
                () => reply.Status,
                () => trailers,
                () => { });
        }

        public override TResponse BlockingUnaryCall<TRequest, TResponse>(
            Method<TRequest, TResponse> method,
            string? host,
            CallOptions options,
            TRequest request) => throw new InvalidOperationException("Blocking calls are not expected.");

        public override AsyncServerStreamingCall<TResponse> AsyncServerStreamingCall<TRequest, TResponse>(
            Method<TRequest, TResponse> method,
            string? host,
            CallOptions options,
            TRequest request) => throw new InvalidOperationException("Server-streaming calls are not expected.");

        public override AsyncClientStreamingCall<TRequest, TResponse> AsyncClientStreamingCall<TRequest, TResponse>(
            Method<TRequest, TResponse> method,
            string? host,
            CallOptions options) => throw new InvalidOperationException("Client-streaming calls are not expected.");

        public override AsyncDuplexStreamingCall<TRequest, TResponse> AsyncDuplexStreamingCall<TRequest, TResponse>(
            Method<TRequest, TResponse> method,
            string? host,
            CallOptions options) => throw new InvalidOperationException("Duplex-streaming calls are not expected.");
    }

#pragma warning disable CA1852, MA0053 // DispatchProxy requires a non-sealed base type.
    private class ThrowingBusProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            throw new InvalidOperationException("The resolver must not use the bus for these responses.");
    }
#pragma warning restore CA1852, MA0053
}
