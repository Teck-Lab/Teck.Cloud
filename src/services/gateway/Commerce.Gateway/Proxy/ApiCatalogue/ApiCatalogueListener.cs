using System.Net;
using System.Security.Cryptography.X509Certificates;
using FastEndpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Scalar.AspNetCore;
using SharedKernel.Infrastructure.Hosting;

namespace Teck.Cloud.Commerce.Gateway.Proxy.ApiCatalogue;

/// <summary>The isolated loopback HTTPS listener; it owns a separate Kestrel host and pipeline.</summary>
internal sealed class ApiCatalogueListener : IHostedService, IAsyncDisposable
{
    private const string ScalarTitle = "Commerce API catalogue";

    private static readonly string[] NoSecuritySchemes = [];

    private readonly ApiCatalogueOptionsProvider _options;
    private readonly ApiCatalogueStore _store;
    private readonly ApiCatalogueEndpointRuntime _runtime;
    private readonly ILogger<ApiCatalogueListener> _logger;
    private WebApplication? _application;
    private X509Certificate2? _certificate;

    /// <summary>Initializes a new instance of the <see cref="ApiCatalogueListener"/> class.</summary>
    /// <param name="options">The live settings provider.</param>
    /// <param name="store">The gateway-owned document cache.</param>
    /// <param name="runtime">The bound loopback host state.</param>
    /// <param name="logger">The catalogue listener logger.</param>
    public ApiCatalogueListener(
        ApiCatalogueOptionsProvider options,
        ApiCatalogueStore store,
        ApiCatalogueEndpointRuntime runtime,
        ILogger<ApiCatalogueListener> logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(logger);
        _options = options;
        _store = store;
        _runtime = runtime;
        _logger = logger;
    }

    /// <inheritdoc/>
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var options = _options.Current;
        if (!options.Enabled)
        {
            return;
        }

        _certificate = LoadCertificate(options);
        var application = Build(options);
        try
        {
            await application.StartAsync(cancellationToken).ConfigureAwait(false);
            _application = application;
            var address = ReadBoundAddress(application);
            _runtime.Bind(address);
            ApiCatalogueLog.ListenerBound(_logger, address);
        }
        catch
        {
            await application.DisposeAsync().ConfigureAwait(false);
            _certificate?.Dispose();
            _certificate = null;
            throw;
        }
    }

    /// <inheritdoc/>
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        var application = _application;
        _application = null;
        if (application is null)
        {
            return;
        }

        await application.StopAsync(cancellationToken).ConfigureAwait(false);
        await application.DisposeAsync().ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        await StopAsync(CancellationToken.None).ConfigureAwait(false);
        _certificate?.Dispose();
        _certificate = null;
    }

    private static X509Certificate2? LoadCertificate(ApiCatalogueOptions options) =>
        string.IsNullOrEmpty(options.CertificatePath)
            ? null
            : X509CertificateLoader.LoadPkcs12FromFile(
                options.CertificatePath,
                options.CertificatePassword,
                X509KeyStorageFlags.EphemeralKeySet);

    private static Uri ReadBoundAddress(WebApplication application)
    {
        var server = application.Services.GetRequiredService<IServer>();
        var address = server.Features.Get<IServerAddressesFeature>()?.Addresses.FirstOrDefault();
        return address is not null && Uri.TryCreate(address, UriKind.Absolute, out var uri)
            ? uri
            : throw new InvalidOperationException("The Commerce API catalogue listener did not bind a loopback address.");
    }

    private static void Listen(KestrelServerOptions kestrel, ApiCatalogueOptions options, X509Certificate2? certificate)
    {
        var address = options.ListenUrl
            ?? throw new InvalidOperationException("The Commerce API catalogue listener address is missing.");
        var port = address.Port;

        void Configure(ListenOptions listen)
        {
            listen.Protocols = HttpProtocols.Http1;
            _ = certificate is null ? listen.UseHttps() : listen.UseHttps(certificate);
        }

        if (string.Equals(address.Host, "[::1]", StringComparison.Ordinal)
            || string.Equals(address.Host, "::1", StringComparison.Ordinal))
        {
            kestrel.Listen(IPAddress.IPv6Loopback, port, Configure);
            return;
        }

        if (string.Equals(address.Host, "localhost", StringComparison.OrdinalIgnoreCase) && port != 0)
        {
            kestrel.ListenLocalhost(port, Configure);
            return;
        }

        kestrel.Listen(IPAddress.Loopback, port, Configure);
    }

    private static void ConfigureScalar(ScalarOptions options, ApiCatalogueOptions current)
    {
        options.Title = ScalarTitle;
        _ = options.WithOpenApiRoutePattern(ApiCatalogueContracts.OpenApiRoutePattern);
        options.HideTestRequestButton = true;
        _ = options.WithAllowedSecuritySchemes(NoSecuritySchemes);
        if (!current.Enabled)
        {
            return;
        }

        foreach (var document in current.Documents.OrderBy(static document => document.Id, StringComparer.Ordinal))
        {
            _ = options.AddDocument(document.Id);
        }
    }

    private WebApplication Build(ApiCatalogueOptions options)
    {
        var builder = WebApplication.CreateSlimBuilder();
        _ = builder.Logging.ClearProviders();
        _ = builder.WebHost.UseSetting(WebHostDefaults.ServerUrlsKey, string.Empty);
        _ = builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.AddServerHeader = false;
            Listen(kestrel, options, _certificate);
        });
        _ = builder.Services.AddRouting();
        _ = builder.Services.AddSingleton(_options);
        _ = builder.Services.AddSingleton(_store);
        _ = builder.Services.AddSingleton(_runtime);

        var guard = new ApiCatalogueEndpointGuard(
            _options,
            _store,
            _runtime,
            new ApiCatalogueBasicAuthentication(options.Password!));
        _ = builder.Services.AddSingleton(guard);
        _ = builder.Services.AddAuthorization();
        List<Type>[] endpoints = [[typeof(GetCatalogueDocumentEndpoint)]];
        _ = builder.Services.AddFastEndpoints(endpoints);
        var application = builder.Build();
        _ = application.Use(guard.InvokeAsync);

        // The document route is registered only on this private loopback application.
        // The public Admin listener owns no catalogue endpoint, so document access is
        // confined by the actual listener rather than by a host or path check.
        application.UseServiceApi();
        _ = application.MapScalarApiReference(
            ApiCatalogueContracts.ScalarPath,
            (scalar, _) =>
            {
                ConfigureScalar(scalar, _options.Current);
                return Task.CompletedTask;
            });
        return application;
    }
}
