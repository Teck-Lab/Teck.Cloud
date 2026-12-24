using System.Reflection;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using SharedKernel.Core.MultiTenancy;
using Shouldly;
using Teck.Cloud.Commerce.Contracts;
using Teck.Cloud.Commerce.Orders.Application.Orders.Responses;
using Teck.Cloud.Commerce.Orders.Domain.Common;
using Teck.Cloud.Commerce.Orders.Host.Grpc.Licensing;
using Wolverine;
using Xunit;
using LicensingV2 = Teck.Cloud.Commerce.Licensing.V2;

namespace Orders.IntegrationTests;

/// <summary>Direct coverage of the real Orders customer license resolver wire contract.</summary>
public sealed class CommerceLicenseResolverTests
{
    private const string LicenseDocument = "fixture-license-document-v1";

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
        license.Document.ShouldBe(LicenseDocument);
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

        // The resolver and its constructor are public; the entry point and result are internal to Orders.Host.
        var method = typeof(CommerceLicenseResolver).GetMethod(
            "ResolveAsync",
            BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("The resolver method was not found.");
        var task = (Task)method.Invoke(resolver, [ActiveOrder(), TestContext.Current.CancellationToken])!;
        await task.ConfigureAwait(true);
        return task.GetType().GetProperty("Result")!.GetValue(task)!;
    }

    private static LicensingV2.LicenseEnvelope Envelope() => new()
    {
        Document = LicenseDocument,
        KeyId = "K1",
        Revision = 1,
        ExpiresAt = Timestamp.FromDateTimeOffset(new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero)),
    };

    private static CustomerOrderDto ActiveOrder()
    {
        var now = new DateTimeOffset(2026, 12, 8, 0, 0, 0, TimeSpan.Zero);
        return new CustomerOrderDto(
            new Guid(0x0f0e0d0c, 0x0b0a, 0x4999, 0x88, 0x77, 0x66, 0x55, 0x44, 0x33, 0x22, 0x11),
            new Guid(0x1a1b1c1d, 0x2e2f, 0x4a3b, 0x8c, 0x4d, 0x5e, 0x6f, 0x70, 0x81, 0x92, 0xa3),
            Tier.Shared,
            [],
            new MoneyDto(1_000, "USD"),
            OrderStatus.Active,
            Revision: 2,
            CreatedAt: now,
            UpdatedAt: now,
            DesiredRevision: 7);
    }

    private static bool IsError(object result) =>
        (bool)(result.GetType().GetProperty("IsError")?.GetValue(result)
            ?? throw new InvalidOperationException("The resolver result has no IsError."));

    private static string ErrorCode(object result)
    {
        var error = (ErrorOr.Error)(result.GetType().GetProperty("FirstError")?.GetValue(result)
            ?? throw new InvalidOperationException("The resolver result has no error."));
        return error.Code;
    }

    private static LicensingV2.LicenseEnvelope? License(object result)
    {
        var value = result.GetType().GetProperty("Value")?.GetValue(result)
            ?? throw new InvalidOperationException("The resolver result has no value.");
        return (LicensingV2.LicenseEnvelope?)value.GetType().GetProperty("License")?.GetValue(value);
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
