using System.Collections.Concurrent;
using Grpc.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Teck.Cloud.Commerce.Contracts;
using Teck.Cloud.Commerce.Orders.V2;
using OrdersApi = Teck.Cloud.Commerce.Orders.V2.Orders;

namespace Licensing.IntegrationTests;

/// <summary>Scripted Orders authority, with real gRPC requests, metadata, statuses, and trailers.</summary>
internal sealed class OrdersAuthority : OrdersApi.OrdersBase
{
    private readonly ConcurrentQueue<Attempt> _attempts = new();
    private Reply _reply = new(Eligible: true);

    internal int CallCount => _attempts.Count;

    /// <inheritdoc/>
    public override Task<CheckCurrentEntitlementResponse> CheckCurrentEntitlement(
        CheckCurrentEntitlementRequest request, ServerCallContext context)
    {
        _attempts.Enqueue(new Attempt(
            request.Clone(),
            context.RequestHeaders.GetValue(CommerceAuth.TenantMetadataKey),
            context.RequestHeaders.GetValue(CommerceAuth.TenantBindingMetadataKey),
            context.RequestHeaders.GetValue(CommerceAuth.OrderBindingMetadataKey),
            context.RequestHeaders.GetValue(CommerceAuth.SubscriptionBindingMetadataKey),
            context.RequestHeaders.GetValue(CommerceAuth.DesiredRevisionBindingMetadataKey),
            context.RequestHeaders.GetValue("authorization")?.StartsWith("Bearer ", StringComparison.Ordinal) == true));
        var reply = Volatile.Read(ref _reply);
        foreach (var errorCode in reply.ErrorCodes ?? [])
        {
            context.ResponseTrailers.Add(CommerceRpc.ErrorTrailer, errorCode);
        }

        context.Status = new Status(reply.Status, string.Empty);
        return Task.FromResult(new CheckCurrentEntitlementResponse { Eligible = reply.Eligible });
    }

    internal Attempt[] ReadAttempts() => [.. _attempts];

    internal void Respond(Reply reply) => Volatile.Write(ref _reply, reply);

    internal WebApplication Build(OwnedLoopbackListener listener)
    {
        var builder = WebApplication.CreateBuilder([]);
        _ = builder.WebHost.ConfigureKestrel(options => options.Listen(
            listener.EndPoint,
            endpoint => endpoint.Protocols = HttpProtocols.Http2));
        _ = builder.Services.AddGrpc();
        _ = builder.Services.AddSingleton(this);
        OwnedLoopbackListener.Attach(builder.Services, listener);
        var application = builder.Build();
        _ = application.MapGrpcService<OrdersAuthority>();
        return application;
    }

    internal sealed record Reply(bool Eligible, StatusCode Status = StatusCode.OK, string[]? ErrorCodes = null);

    internal sealed record Attempt(
        CheckCurrentEntitlementRequest Request,
        string? Tenant,
        string? BoundTenant,
        string? BoundOrder,
        string? BoundSubscription,
        string? BoundRevision,
        bool HasBearer);
}
