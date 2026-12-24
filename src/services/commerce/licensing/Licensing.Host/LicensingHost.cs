using Grpc.AspNetCore.Server;
using JasperFx;
using JasperFx.CodeGeneration;
using Microsoft.EntityFrameworkCore;
using SharedKernel.Core.MultiTenancy;
using SharedKernel.Infrastructure.Auth;
using SharedKernel.Infrastructure.Hosting;
using SharedKernel.Infrastructure.MultiTenancy;
using SharedKernel.Persistence.Caching;
using Teck.Cloud.Commerce.Contracts;
using Teck.Cloud.Commerce.Licensing.Application.Entitlements.Features.GetCurrentLicense.V1;
using Teck.Cloud.Commerce.Licensing.Application.Entitlements.Ports;
using Teck.Cloud.Commerce.Licensing.Host.Composition;
using Teck.Cloud.Commerce.Licensing.Host.Grpc;
using Teck.Cloud.Commerce.Licensing.Infrastructure;
using Teck.Cloud.Commerce.Licensing.Infrastructure.Database;
using Teck.Cloud.Commerce.Licensing.Infrastructure.Messaging;
using Teck.Cloud.Commerce.Licensing.Infrastructure.Security;
using Wolverine;
using Wolverine.EntityFrameworkCore;
using OrdersRpc = Teck.Cloud.Commerce.Orders.V2;

namespace Teck.Cloud.Commerce.Licensing.Host;

/// <summary>Composes the separate licensing process without opening a database during Build.</summary>
public static class LicensingHost
{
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

        LicensingTransport.ConfigureTransport(builder, runtime.Listener);
        AddHostServices(builder, connections, runtime);
        builder.Services.AddServiceApi("licensing", "Commerce Licensing API", [ServiceApi.V1]);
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
        var commerceTransport = LicensingTransport.ReadCommerceTransport(configuration, environment);
        var listener = LicensingTransport.ReadGrpcListener(configuration, commerceTransport, environment);
        LicensingTransport.ValidateFallbackListeners(configuration, commerceTransport, environment, listener);
        var ordersAddress = LicensingTransport.ParseOrdersAddress(connections.OrdersAddress, commerceTransport, environment);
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
        _ = builder.Services.AddCommerceLicensingServiceAuth(runtime.Auth);
        _ = builder.Services.AddGrpcClient<OrdersRpc.Orders.OrdersClient>(options => options.Address = runtime.OrdersAddress)
            .AddCommerceOperationCredentials(CommerceAuth.OrdersGrpcAudience, runtime.CommerceTransport);
    }

    private static void AddMessaging(WebApplicationBuilder builder, LicensingConnections connections)
    {
#if !COMMERCE_WOLVERINE_CODEGEN
        SharedKernel.Infrastructure.Messaging.GeneratedHandlerRegistry.Require(typeof(LicensingHost).Assembly, "Commerce static Wolverine registry invalid:");
#endif
        _ = builder.UseWolverine(options =>
        {
            options.ApplicationAssembly = typeof(LicensingHost).Assembly;
            options.ServiceName = typeof(LicensingHost).Assembly.GetName().Name!;
            options.AutoBuildMessageStorageOnStartup = AutoCreate.None;
            _ = options.Discovery.IncludeAssembly(typeof(GetCurrentLicenseQuery).Assembly);
            _ = options.Discovery.IncludeAssembly(typeof(LicensingHost).Assembly);
            options.ConfigureLicensingMessaging(connections.Write, LicensingMigrationRunner.MessagingSchema, new Uri(connections.Broker));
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

    private static void ConfigurePipeline(WebApplication app, ServiceListener? listener)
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
                && listener?.Matches(context) != true)
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                context.Response.ContentLength = 0;
                return Task.CompletedTask;
            }

            return next(context);
        });
        _ = app.UseAuthentication();
        _ = app.UseAuthorization();
        app.UseServiceApi();
        _ = app.MapGrpcService<LicensingGrpcService>();
        app.MapFoundationHealth();
    }

    private sealed record LicensingConnections(
        string Write,
        string Read,
        string Broker,
        string OrdersAddress,
        string Redis,
        string TenantReaderSecret);

    private sealed record LicensingRuntimeOptions(
        bool StandaloneRedis,
        LicensingKeyRingOptions KeyRing,
        CommerceAuthOptions Auth,
        IdentityTransport CommerceTransport,
        Uri OrdersAddress,
        ServiceListener? Listener);
}
