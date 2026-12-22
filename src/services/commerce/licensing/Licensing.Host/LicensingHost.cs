using System.Net;
using Grpc.AspNetCore.Server;
using JasperFx;
using JasperFx.CodeGeneration;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.EntityFrameworkCore;
using SharedKernel.Core.MultiTenancy;
using SharedKernel.Infrastructure.Auth;
using SharedKernel.Infrastructure.Hosting;
using SharedKernel.Infrastructure.Messaging;
using SharedKernel.Infrastructure.MultiTenancy;
using SharedKernel.Persistence.Caching;
using Teck.Cloud.Commerce.Contracts;
using Teck.Cloud.Commerce.Licensing.Application.Entitlements.Features.GetCurrentLicense.V1;
using Teck.Cloud.Commerce.Licensing.Application.Entitlements.Ports;
using Teck.Cloud.Commerce.Licensing.Infrastructure;
using Teck.Cloud.Commerce.Licensing.Infrastructure.Database;
using Teck.Cloud.Commerce.Licensing.Infrastructure.Security;
using Wolverine;
using Wolverine.EntityFrameworkCore;
using Wolverine.ErrorHandling;
using Wolverine.RabbitMQ;
using OrdersV2 = Teck.Cloud.Commerce.Orders.V2;

namespace Teck.Cloud.Commerce.Licensing.Host;

/// <summary>Composes the separate licensing process without opening a database during Build.</summary>
public static class LicensingHost
{
    private const string VersionedDocumentPath = "/openapi/licensing-v1.json";

    private const string VersionedDocument =
        """
        {"openapi":"3.0.0","info":{"title":"Commerce Licensing API","version":"1.0.0"},"paths":{},"x-teck-document-id":"licensing-v1"}
        """;

    /// <summary>Builds the licensing web application from trusted configuration.</summary>
    /// <param name="args">Host configuration arguments.</param>
    /// <returns>The composed application; nothing is migrated or started.</returns>
    public static WebApplication Build(string[] args) => Build(args, configureServices: null);

    /// <summary>Builds the licensing web application with an optional test-only service override.</summary>
    /// <param name="args">Host configuration arguments.</param>
    /// <param name="configureServices">Optional final registrations; never a production feature switch.</param>
    /// <returns>The composed application; nothing is migrated or started.</returns>
    /// <exception cref="InvalidOperationException">A required host setting is missing or the tenant directory is not registered.</exception>
    public static WebApplication Build(string[] args, Action<IServiceCollection>? configureServices)
    {
        var builder = WebApplication.CreateBuilder(args);
        builder.AddFoundationHost();
        var connections = ReadConnections(builder.Configuration);
        var runtime = ReadRuntimeOptions(builder.Configuration, builder.Environment, connections);
        if (runtime.StandaloneRedis && !builder.Environment.IsEnvironment("Testing"))
        {
            throw new InvalidOperationException("CommerceLicensing:Redis:Standalone is permitted only in the Testing environment.");
        }

        ConfigureTransport(builder, runtime.Listener);
        AddHostServices(builder, connections, runtime);
        AddMessaging(builder, connections);
        configureServices?.Invoke(builder.Services);
        var app = builder.Build();
        ConfigurePipeline(app, runtime.Listener);
        return app;
    }

    /// <summary>Applies service-owned migrations without starting the host.</summary>
    /// <param name="args">Process arguments.</param>
    /// <returns>The migration task.</returns>
    public static Task MigrateAsync(string[] args) => MigrateAsync(args, CancellationToken.None);

    /// <summary>Applies service-owned migrations without starting the host.</summary>
    /// <param name="args">Process arguments.</param>
    /// <param name="cancellationToken">Migration cancellation.</param>
    /// <returns>The migration task.</returns>
    public static Task MigrateAsync(string[] args, CancellationToken cancellationToken) => LicensingMigrationRunner.RunAsync(args, cancellationToken);

    private static LicensingConnections ReadConnections(ConfigurationManager configuration)
    {
        var writeConnection = configuration.GetConnectionString("LicensingWrite")
            ?? throw new InvalidOperationException("The LicensingWrite connection string is required.");
        var readConnection = configuration.GetConnectionString("LicensingRead") ?? writeConnection;
        var broker = configuration.GetConnectionString("rabbitmq")
            ?? configuration["RabbitMq:Uri"]
            ?? throw new InvalidOperationException("A RabbitMQ connection is required.");
        var ordersAddress = configuration["CommerceOrders:GrpcAddress"]
            ?? throw new InvalidOperationException("CommerceOrders:GrpcAddress is required.");
        var redis = configuration.GetConnectionString("redis")
            ?? throw new InvalidOperationException("The redis connection string is required for tenant directory resolution.");
        var tenantReaderSecret = configuration["Commerce:Identity:TenantReaderSecret"]
            ?? throw new InvalidOperationException("Commerce:Identity:TenantReaderSecret is required.");
        return new LicensingConnections(writeConnection, readConnection, broker, ordersAddress, redis, tenantReaderSecret);
    }

    private static LicensingRuntimeOptions ReadRuntimeOptions(
        ConfigurationManager configuration,
        IHostEnvironment environment,
        LicensingConnections connections)
    {
        // Listener and Commerce transport policy are fixed before any credential composition. The
        // identity transport never selects the Orders workload hop, and a cleartext receiving listener
        // exists only in the isolated literal-loopback profile.
        var commerceTransport = ReadCommerceTransport(configuration, environment);
        var listener = ReadGrpcListener(configuration, commerceTransport, environment);
        ValidateFallbackListeners(configuration, commerceTransport, environment, listener);
        var ordersAddress = ParseOrdersAddress(connections.OrdersAddress, commerceTransport, environment);
        var standaloneRedis = configuration.GetValue("CommerceLicensing:Redis:Standalone", defaultValue: false);
        var keyRing = LicensingKeyRingOptions.FromConfiguration(configuration.GetSection(LicensingKeyRingOptions.SectionName));
        var auth = CommerceAuth.FromConfiguration(configuration);
        return new LicensingRuntimeOptions(
            standaloneRedis,
            keyRing,
            auth,
            commerceTransport,
            ordersAddress,
            listener);
    }

    private static IdentityTransport ReadCommerceTransport(ConfigurationManager configuration, IHostEnvironment environment)
    {
        var value = configuration["Commerce:ServiceTransport"] ?? configuration["Commerce:Transport"];
        var transport = string.IsNullOrWhiteSpace(value)
            ? IdentityTransport.Https
            : RequiredCommerceTransport(value);
        Require(
            transport != IdentityTransport.IsolatedDevelopment || IsTestingOrDevelopment(environment.EnvironmentName),
            "Commerce:ServiceTransport may select IsolatedDevelopment only in Testing or Development.");
        return transport;
    }

    private static IdentityTransport RequiredCommerceTransport(string value) =>
        Enum.TryParse<IdentityTransport>(value, ignoreCase: true, out var parsed) && Enum.IsDefined(parsed)
            ? parsed
            : throw new InvalidOperationException("Commerce:ServiceTransport must be Https, AmbientMesh or IsolatedDevelopment.");

    private static GrpcListener? ReadGrpcListener(
        ConfigurationManager configuration,
        IdentityTransport transport,
        IHostEnvironment environment)
    {
        var cleartextHttp2 = configuration.GetValue("CommerceLicensing:Grpc:CleartextHttp2", defaultValue: false);
        var value = configuration["CommerceLicensing:Grpc:ListenUrl"];
        if (string.IsNullOrWhiteSpace(value))
        {
            return cleartextHttp2
                ? throw new InvalidOperationException(
                    "CommerceLicensing:Grpc:CleartextHttp2 requires an explicitly configured loopback ListenUrl.")
                : null;
        }

        if (!Uri.TryCreate(value, UriKind.Absolute, out var url)
            || url.UserInfo.Length != 0
            || url.Query.Length != 0
            || url.Fragment.Length != 0
            || !IsRootPath(url.AbsolutePath)
            || url.IsDefaultPort
            || url.Port == 0
            || (!string.Equals(url.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal)
                && !string.Equals(url.Scheme, Uri.UriSchemeHttp, StringComparison.Ordinal)))
        {
            throw new InvalidOperationException(
                "CommerceLicensing:Grpc:ListenUrl must be an absolute HTTP(S) URL with an explicit port"
                + " and no user information, query or fragment.");
        }

        var cleartext = string.Equals(url.Scheme, Uri.UriSchemeHttp, StringComparison.Ordinal);
        if (cleartext != cleartextHttp2)
        {
            throw new InvalidOperationException(
                "CommerceLicensing:Grpc:CleartextHttp2 must match the configured ListenUrl scheme.");
        }

        if (!IPAddress.TryParse(url.Host, out var address)
            || NormalizeAddress(address).Equals(IPAddress.Any)
            || address.Equals(IPAddress.IPv6Any))
        {
            throw new InvalidOperationException(
                "CommerceLicensing:Grpc:ListenUrl must bind a specific IP address, not a DNS name or wildcard.");
        }

        var httpPrefix = Uri.UriSchemeHttp + Uri.SchemeDelimiter;
        Require(
            !cleartext
                || (transport == IdentityTransport.IsolatedDevelopment
                    && IsTestingOrDevelopment(environment.EnvironmentName)
                    && (value.StartsWith(httpPrefix + "127.0.0.1:", StringComparison.OrdinalIgnoreCase)
                        || value.StartsWith(httpPrefix + "[::1]:", StringComparison.OrdinalIgnoreCase))),
            "A cleartext Licensing gRPC listener is permitted only on literal 127.0.0.1 or ::1 under IsolatedDevelopment in Testing or Development.");
        return new GrpcListener(address, url.Port, cleartext);
    }

    private static void ValidateFallbackListeners(
        ConfigurationManager configuration,
        IdentityTransport transport,
        IHostEnvironment environment,
        GrpcListener? listener)
    {
        if (listener is not null)
        {
            return;
        }

        var urls = configuration["urls"];
        if (string.IsNullOrWhiteSpace(urls))
        {
            return;
        }

        foreach (var value in urls.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!Uri.TryCreate(value, UriKind.Absolute, out var url)
                || url.UserInfo.Length != 0
                || url.Query.Length != 0
                || url.Fragment.Length != 0
                || !string.Equals(url.AbsolutePath, "/", StringComparison.Ordinal)
                || (!string.Equals(url.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal)
                    && !string.Equals(url.Scheme, Uri.UriSchemeHttp, StringComparison.Ordinal)))
            {
                throw new InvalidOperationException(
                    "Licensing listeners must be absolute HTTP(S) origins without path, query, fragment or user information.");
            }

            if (string.Equals(url.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal))
            {
                continue;
            }

            if (transport != IdentityTransport.IsolatedDevelopment
                || !IsTestingOrDevelopment(environment.EnvironmentName)
                || url.IsDefaultPort
                || !IPAddress.TryParse(url.Host.Trim('[', ']'), out var address)
                || !IPAddress.IsLoopback(address))
            {
                throw new InvalidOperationException(
                    "A cleartext Licensing listener is permitted only as a literal 127.0.0.1 or ::1 URL"
                    + " with an explicit port under IsolatedDevelopment in Testing or Development.");
            }
        }
    }

    private static Uri ParseOrdersAddress(string value, IdentityTransport transport, IHostEnvironment environment)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var address)
            || address.UserInfo.Length != 0
            || address.Query.Length != 0
            || address.Fragment.Length != 0
            || (!string.Equals(address.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal)
                && !string.Equals(address.Scheme, Uri.UriSchemeHttp, StringComparison.Ordinal)))
        {
            throw new InvalidOperationException(
                "CommerceOrders:GrpcAddress must be an absolute HTTP(S) URI without user information, query or fragment.");
        }

        var https = string.Equals(address.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal);
        var isolatedLoopback = transport == IdentityTransport.IsolatedDevelopment
            && IsTestingOrDevelopment(environment.EnvironmentName)
            && !address.IsDefaultPort
            && IPAddress.TryParse(address.Host.Trim('[', ']'), out var ip)
            && IPAddress.IsLoopback(ip);
        return https || isolatedLoopback
            ? address
            : throw new InvalidOperationException(
                "CommerceOrders:GrpcAddress must use HTTPS, or cleartext only as a literal loopback"
                + " address with an explicit port under IsolatedDevelopment in Testing or Development.");
    }

    private static void ConfigureTransport(WebApplicationBuilder builder, GrpcListener? listener)
    {
        var kestrel = builder.Configuration.GetSection("Kestrel");
        if (listener is not null
            && (kestrel.GetSection("Endpoints").GetChildren().Any()
                || builder.Configuration.GetValue<bool>(WebHostDefaults.PreferHostingUrlsKey)))
        {
            throw new InvalidOperationException(
                "CommerceLicensing:Grpc:ListenUrl cannot be combined with Kestrel endpoints or preferred hosting URLs.");
        }

        _ = builder.WebHost.ConfigureKestrel(options =>
        {
            if (listener is not null)
            {
                _ = options.Configure(kestrel, reloadOnChange: false);
                options.Listen(listener.Address, listener.Port, endpoint =>
                {
                    endpoint.Protocols = listener.Cleartext ? HttpProtocols.Http2 : HttpProtocols.Http1AndHttp2;
                    if (!listener.Cleartext)
                    {
                        _ = endpoint.UseHttps();
                    }
                });
                return;
            }

            options.ConfigureEndpointDefaults(endpoint => endpoint.Protocols = HttpProtocols.Http1AndHttp2);
        });
    }

    private static void AddHostServices(
        WebApplicationBuilder builder,
        LicensingConnections connections,
        LicensingRuntimeOptions runtime)
    {
        _ = builder.Services.AddLicensingInfrastructure(runtime.KeyRing);
        _ = runtime.StandaloneRedis
            ? builder.Services.AddFoundationStandaloneRedis(connections.Redis)
            : builder.Services.AddFoundationRedis(connections.Redis);

        _ = builder.Services.AddFoundationKeycloakAdmin(
            new Keycloak.AuthServices.Sdk.Kiota.KeycloakAdminClientOptions
            {
                AuthServerUrl = runtime.Auth.ServerUrl.ToString(),
                Realm = runtime.Auth.Realm,
                Resource = "tenant-reader",
                Credentials = new() { Secret = connections.TenantReaderSecret },
            },
            runtime.Auth.Transport);
        _ = builder.Services.AddKeycloakTenantStore();
        _ = builder.Services.AddDbContext<LicensingReadDbContext>(options => options.UseNpgsql(connections.Read));
        _ = builder.Services.AddDbContextWithWolverineIntegration<LicensingWriteDbContext>(
            options => options.UseNpgsql(connections.Write, provider => provider.MigrationsAssembly(typeof(LicensingWriteDbContext).Assembly.GetName().Name)),
            LicensingMigrationRunner.MessagingSchema);
        _ = builder.Services.AddCommerceLicensingServiceAuthV2(runtime.Auth);
        _ = builder.Services.AddGrpcClient<OrdersV2.Orders.OrdersClient>(options => options.Address = runtime.OrdersAddress)
            .AddCommerceOperationCredentials(CommerceAuth.OrdersGrpcAudience, runtime.CommerceTransport);
    }

    private static void AddMessaging(WebApplicationBuilder builder, LicensingConnections connections)
    {
        RequireGeneratedHandlerRegistry();
        _ = builder.UseWolverine(options =>
        {
            options.ApplicationAssembly = typeof(LicensingHost).Assembly;
            options.ServiceName = typeof(LicensingHost).Assembly.GetName().Name!;
            options.AutoBuildMessageStorageOnStartup = AutoCreate.None;
            _ = options.Discovery.IncludeAssembly(typeof(GetCurrentLicenseQuery).Assembly);
            _ = options.Discovery.IncludeAssembly(typeof(LicensingHost).Assembly);
            options.UseFoundationMessaging<LicensingWriteDbContext>(connections.Write, LicensingMigrationRunner.MessagingSchema);
            _ = options.CodeGeneration.AlwaysUseServiceLocationFor<ITenantDirectory>();
            _ = options.CodeGeneration.AlwaysUseServiceLocationFor<OrdersV2.Orders.OrdersClient>();
            options.UseRequiredRabbitMq(new Uri(connections.Broker));
            options.RouteJsonIntegrationEvent<LicenseStateEvent>(CommerceMessaging.LicenseState);
            _ = options.ListenToRabbitQueue(CommerceMessaging.LicenseDesired);
            _ = options.UseRabbitMq(new Uri(connections.Broker)).AutoProvision()
                .DeclareExchange(CommerceMessaging.LicenseDesired, exchange => exchange.BindQueue(CommerceMessaging.LicenseDesired));
            _ = options.OnException<DbUpdateConcurrencyException>()
                .RetryWithCooldown(TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(250), TimeSpan.FromSeconds(1));
            _ = options.OnException<DbUpdateException>()
                .RetryWithCooldown(TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(250), TimeSpan.FromSeconds(1));
#if COMMERCE_WOLVERINE_CODEGEN
            options.CodeGeneration.TypeLoadMode = TypeLoadMode.Dynamic;
            options.CodeGeneration.SourceCodeWritingEnabled = true;
            options.CodeGeneration.GeneratedCodeOutputPath = "Internal/Generated";
#else
            options.CodeGeneration.TypeLoadMode = TypeLoadMode.Static;
            options.CodeGeneration.SourceCodeWritingEnabled = false;
#endif
            _ = options.Services.Configure<JasperFxOptions>(configuration =>
            {
#if COMMERCE_WOLVERINE_CODEGEN
                configuration.Development.GeneratedCodeMode = TypeLoadMode.Dynamic;
                configuration.Development.SourceCodeWritingEnabled = true;
                configuration.Development.AssertAllPreGeneratedTypesExist = false;
                configuration.Production.GeneratedCodeMode = TypeLoadMode.Dynamic;
                configuration.Production.SourceCodeWritingEnabled = true;
                configuration.Production.AssertAllPreGeneratedTypesExist = false;
#else
                configuration.Development.GeneratedCodeMode = TypeLoadMode.Static;
                configuration.Development.AssertAllPreGeneratedTypesExist = true;
                configuration.Production.GeneratedCodeMode = TypeLoadMode.Static;
                configuration.Production.AssertAllPreGeneratedTypesExist = true;
#endif
            });
        });
    }

    private static void RequireGeneratedHandlerRegistry()
    {
#if !COMMERCE_WOLVERINE_CODEGEN
        var assembly = typeof(LicensingHost).Assembly;
        bool valid;
        try
        {
            valid = HasValidGeneratedHandlerRegistry(assembly);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            throw new InvalidOperationException(InvalidRegistryDiagnostic(assembly), exception);
        }

        if (!valid)
        {
            throw new InvalidOperationException(InvalidRegistryDiagnostic(assembly));
        }
#endif
    }

#if !COMMERCE_WOLVERINE_CODEGEN
    private static bool HasValidGeneratedHandlerRegistry(System.Reflection.Assembly assembly)
    {
        var registries = assembly.ExportedTypes
            .Where(type => type is { IsClass: true, IsAbstract: false }
                && typeof(Wolverine.Runtime.Handlers.HandlerRegistry).IsAssignableFrom(type))
            .ToArray();
        return registries.Length == 1
            && string.Equals(registries[0].Name, Wolverine.Runtime.Handlers.HandlerRegistry.GeneratedTypeName, StringComparison.Ordinal)
            && registries[0].GetConstructor(Type.EmptyTypes) is { } constructor
            && constructor.Invoke(parameters: null) is Wolverine.Runtime.Handlers.HandlerRegistry registry
            && registry.HandlerTypes() is { Length: > 0 }
            && registry.MessageTypes() is not null;
    }

    private static string InvalidRegistryDiagnostic(System.Reflection.Assembly assembly) =>
        $"Commerce static Wolverine registry invalid: {assembly.GetName().Name ?? "Teck.Cloud.Commerce.Licensing.Host"}";
#endif

    private static void ConfigurePipeline(WebApplication app, GrpcListener? listener)
    {
        // A malformed or missing active signing key must stop process startup.
        _ = app.Services.GetRequiredService<ILicenseDocumentService>();
        if (!app.Services.GetRequiredService<IServiceProviderIsService>().IsService(typeof(ITenantDirectory)))
        {
            throw new InvalidOperationException("Commerce licensing requires a registered ITenantDirectory.");
        }

        // Endpoint metadata identifies the RPC; only the transport's socket can admit it.
        _ = app.UseRouting();
        _ = app.Use((context, next) =>
        {
            var isGrpc = context.GetEndpoint()?.Metadata.GetMetadata<GrpcMethodMetadata>() is not null;
            if ((isGrpc || context.Request.Path.StartsWithSegments("/openapi", StringComparison.OrdinalIgnoreCase))
                && !IsListenerConnection(context, listener))
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                context.Response.ContentLength = 0;
                return Task.CompletedTask;
            }

            return next(context);
        });
        _ = app.UseAuthentication();
        _ = app.UseAuthorization();
        _ = app.MapGet(
            VersionedDocumentPath,
            static () => Results.Text(VersionedDocument, "application/json"));
        _ = app.MapGrpcService<LicensingGrpcService>();
        app.MapFoundationHealth();
    }

    private static bool IsListenerConnection(HttpContext context, GrpcListener? listener)
    {
        var connection = context.Connection;

        // The socket endpoint is independent of request metadata rewritten by forwarding middleware.
        return listener is not null
            && connection.LocalIpAddress is { } local
            && connection.LocalPort == listener.Port
            && NormalizeAddress(local).Equals(NormalizeAddress(listener.Address))
            && (listener.Cleartext
                ? context.Features.Get<IConnectionSocketFeature>()?.Socket.RemoteEndPoint is IPEndPoint peer
                    && IsCommerceLoopback(NormalizeAddress(peer.Address))
                : context.Features.Get<ITlsHandshakeFeature>() is not null);
    }

    private static bool IsCommerceLoopback(IPAddress address) =>
        address.Equals(IPAddress.Loopback) || address.Equals(IPAddress.IPv6Loopback);

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    private static IPAddress NormalizeAddress(IPAddress address) =>
        address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    private static bool IsRootPath(string path) =>
        path.Length == 0 || string.Equals(path, "/", StringComparison.Ordinal);

    private static bool IsTestingOrDevelopment(string environmentName) =>
        string.Equals(environmentName, "Testing", StringComparison.OrdinalIgnoreCase)
        || string.Equals(environmentName, Environments.Development, StringComparison.OrdinalIgnoreCase);

    private sealed record LicensingConnections(
        string Write,
        string Read,
        string Broker,
        string OrdersAddress,
        string Redis,
        string TenantReaderSecret);

    private sealed record GrpcListener(IPAddress Address, int Port, bool Cleartext);

    private sealed record LicensingRuntimeOptions(
        bool StandaloneRedis,
        LicensingKeyRingOptions KeyRing,
        CommerceAuthOptions Auth,
        IdentityTransport CommerceTransport,
        Uri OrdersAddress,
        GrpcListener? Listener);
}
