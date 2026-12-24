using System.Net;
using FastEndpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using SharedKernel.Infrastructure.Hosting;

namespace Commerce.TestSupport;

/// <summary>A service outside Commerce with two OpenAPI releases and an unchanged v1 operation.</summary>
public static class CatalogueReleaseFixture
{
    /// <summary>Builds a loopback service using the production FastEndpoints registrations.</summary>
    /// <returns>The unstarted service host.</returns>
    public static WebApplication Build()
    {
        var builder = WebApplication.CreateBuilder();
        _ = builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        _ = builder.Services.AddAuthorization();
        List<Type> endpoints = [typeof(Stock), typeof(StockV3), typeof(Locations)];
        builder.Services.AddServiceApi("inventory-items", "Inventory", [1, 3], endpoints);
        var app = builder.Build();
        app.UseServiceApi();
        return app;
    }

    internal sealed class Stock : EndpointWithoutRequest
    {
        /// <inheritdoc/>
        public override void Configure()
        {
            Get("/{version}/stock");
            _ = Version(1);
            Options(route => route.WithName("readStock"));
        }

        /// <inheritdoc/>
        public override Task HandleAsync(CancellationToken ct) => Task.CompletedTask;
    }

    internal sealed class StockV3 : EndpointWithoutRequest
    {
        /// <inheritdoc/>
        public override void Configure()
        {
            Get("/{version}/stock");
            _ = Version(3);
            Options(route => route.WithName("readStockV3"));
        }

        /// <inheritdoc/>
        public override Task HandleAsync(CancellationToken ct) => Task.CompletedTask;
    }

    internal sealed class Locations : EndpointWithoutRequest
    {
        /// <inheritdoc/>
        public override void Configure()
        {
            Get("/{version}/locations");
            _ = Version(1);
            Options(route => route.WithName("listLocations"));
        }

        /// <inheritdoc/>
        public override Task HandleAsync(CancellationToken ct) => Task.CompletedTask;
    }
}
