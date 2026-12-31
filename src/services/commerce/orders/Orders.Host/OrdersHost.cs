using Grpc.AspNetCore.Server;
using JasperFx;
using JasperFx.CodeGeneration;
using Keycloak.AuthServices.Sdk.Kiota;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Options;
using SharedKernel.Infrastructure.Auth;
using SharedKernel.Infrastructure.Hosting;
using SharedKernel.Infrastructure.Http;
using SharedKernel.Infrastructure.MultiTenancy;
using SharedKernel.Persistence.Caching;
using SharedKernel.Persistence.Database;
using Teck_Cloud_Commerce_Orders_Host;
using Teck.Cloud.Commerce.Contracts;
using Teck.Cloud.Commerce.Orders.Application;
using Teck.Cloud.Commerce.Orders.Application.Catalog;
using Teck.Cloud.Commerce.Orders.Application.Orders.EventHandlers.IntegrationEvents;
using Teck.Cloud.Commerce.Orders.Application.Orders.Ports;
using Teck.Cloud.Commerce.Orders.Application.Orders.Settings;
using Teck.Cloud.Commerce.Orders.Host.Composition;
using Teck.Cloud.Commerce.Orders.Host.Grpc;
using Teck.Cloud.Commerce.Orders.Host.Http;
using Teck.Cloud.Commerce.Orders.Host.Workers;
using Teck.Cloud.Commerce.Orders.Infrastructure;
using Teck.Cloud.Commerce.Orders.Infrastructure.Clients.Licensing;
using Teck.Cloud.Commerce.Orders.Infrastructure.Clients.Placement;
using Teck.Cloud.Commerce.Orders.Infrastructure.Clients.Stripe;
using Teck.Cloud.Commerce.Orders.Infrastructure.Messaging;
using Wolverine;
using Wolverine.FluentValidation;
using LicensingRpc = Teck.Cloud.Commerce.Licensing.V2;

namespace Teck.Cloud.Commerce.Orders.Host;

/// <summary>Host composition for the Orders service.</summary>
public static class OrdersHost
{
    private const int LicensingMaxReceiveBytes = 16 * 1024 * 1024;

    /// <summary>Builds the service host without starting it.</summary>
    /// <param name="args">Process arguments.</param>
    /// <returns>The composed application.</returns>
    /// <exception cref="InvalidOperationException">A required host setting is missing or unsafe.</exception>
    public static WebApplication Build(string[] args) => Build(args, configureServices: null, configureWolverine: null);

    /// <summary>Builds the service host with an isolated test hook for replacing foundational services.</summary>
    /// <param name="args">Process arguments.</param>
    /// <param name="configureServices">An optional final registration callback used by isolated tests.</param>
    /// <returns>The composed application.</returns>
    /// <exception cref="InvalidOperationException">A required host setting is missing or unsafe.</exception>
    public static WebApplication Build(string[] args, Action<IServiceCollection>? configureServices) =>
        Build(args, configureServices, configureWolverine: null);

    /// <summary>Builds the service host with isolated service and pre-build Wolverine hooks.</summary>
    /// <param name="args">Process arguments.</param>
    /// <param name="configureServices">An optional final registration callback used by isolated tests.</param>
    /// <param name="configureWolverine">An optional pre-build Wolverine configuration callback used by isolated tests.</param>
    /// <returns>The composed application.</returns>
    /// <exception cref="InvalidOperationException">A required host setting is missing or unsafe.</exception>
    public static WebApplication Build(
        string[] args,
        Action<IServiceCollection>? configureServices,
        Action<WolverineOptions>? configureWolverine)
    {
        var builder = WebApplication.CreateBuilder(args);
        var configuration = builder.Configuration;
        var section = configuration.GetSection("CommerceOrders");
        var identity = OrdersTransport.ReadIdentity(section, builder.Environment);
        var licensing = CommerceLicensingSettings.Load(section, builder.Environment);
        var serviceTransport = OrdersTransport.ReadCommerceTransport(configuration, builder.Environment);
        var listeners = OrdersTransport.ConfigureListeners(builder, section, serviceTransport);
        AddHostServices(builder, configuration, section, identity, licensing, configureWolverine);
        configureServices?.Invoke(builder.Services);
        OrdersTenantDirectoryRegistration.AddOrdersTenantDirectory(builder.Services);
        var app = builder.Build();
#if !COMMERCE_WOLVERINE_CODEGEN
        // Eagerly construct the one immutable catalog snapshot before ordinary host readiness.
        _ = app.Services.GetRequiredService<CatalogSnapshot>();
#endif
        ConfigurePipeline(app, listeners.Http, listeners.Grpc);
        return app;
    }

    /// <summary>Applies service-owned migrations and exits without starting the host.</summary>
    /// <param name="args">Process arguments.</param>
    /// <returns>The migration task.</returns>
    public static Task MigrateAsync(string[] args) => MigrateAsync(args, CancellationToken.None);

    /// <summary>Applies service-owned migrations and exits without starting the host.</summary>
    /// <param name="args">Process arguments.</param>
    /// <param name="cancellationToken">Migration cancellation.</param>
    /// <returns>The migration task.</returns>
    public static Task MigrateAsync(string[] args, CancellationToken cancellationToken) => OrdersMigrationRunner.RunAsync(args, cancellationToken);

    private static void AddHostServices(
        WebApplicationBuilder builder,
        IConfiguration configuration,
        IConfigurationSection section,
        (OrdersIdentityOptions Identity, Uri ServerUrl, IdentityTransport Transport) identity,
        CommerceLicensingSettings licensing,
        Action<WolverineOptions>? configureWolverine)
    {
        builder.AddFoundationHost();
        _ = builder.Services.Configure<ForwardedHeadersOptions>(options =>
            options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto);
        _ = builder.Services.AddPersistenceFoundation();
        _ = builder.Services.AddPublicProblemContract<OrdersPublicProblemContract>();
        _ = builder.Services.AddSingleton<IFailureAction<LicenseStateEvent>, LicenseStateValidationFailureAction>();
        AddOrdersServices(builder, configuration, section);
        AddIdentityServices(builder, identity);
        AddLicensingServices(builder, identity, licensing);
        AddMessaging(builder, configuration, configureWolverine);

        // Start Wolverine before workers can claim durable work and dispatch commands.
        _ = builder.Services.AddHostedService<PlacementProbeWorker>();
        _ = builder.Services.AddHostedService<ProviderReconciliationWorker>();
    }

    private static void AddOrdersServices(WebApplicationBuilder builder, IConfiguration configuration, IConfigurationSection section)
    {
        var catalog = section.GetSection("Catalog");
        ValidateCatalogConfigurationShape(catalog);
        _ = builder.Services.AddOrdersApplication();
        _ = builder.Services.AddOrdersInfrastructure(configuration);
        _ = builder.Services.Configure<CatalogOptions>(catalog);
        _ = builder.Services.AddSingleton<CatalogSnapshot>(CreateCatalogSnapshot);
        _ = builder.Services.Configure<OrderProductFamilyHistoryOptions>(section.GetSection("ProductFamilyHistory"));
        _ = builder.Services.AddSingleton<IValidateOptions<OrderProductFamilyHistoryOptions>, OrderProductFamilyHistoryOptionsValidation>();
        _ = builder.Services.AddOptions<OrderProductFamilyHistoryOptions>().ValidateOnStart();
        _ = builder.Services.Configure<PlacementProbeOptions>(section.GetSection("Probe"));
        _ = builder.Services.Configure<ProviderWorkOptions>(section.GetSection("ProviderWork"));
        _ = builder.Services.Configure<OrderCursorOptions>(section.GetSection("Cursor"));
        _ = builder.Services.AddCommerceStripe(configuration);
        _ = builder.Services.AddCommercePlacement(configuration);
        var redis = configuration.GetConnectionString("redis");
        if (string.IsNullOrWhiteSpace(redis))
        {
            throw new InvalidOperationException("ConnectionStrings:redis is required.");
        }

        var standaloneRedis = section.GetValue("Redis:Standalone", defaultValue: false);
        if (standaloneRedis && !builder.Environment.IsEnvironment("Testing"))
        {
            throw new InvalidOperationException("CommerceOrders:Redis:Standalone is permitted only in the Testing environment.");
        }

        _ = standaloneRedis
            ? builder.Services.AddFoundationStandaloneRedis(redis)
            : builder.Services.AddFoundationRedis(redis);
        _ = builder.Services.AddGrpc();

        builder.Services.AddServiceApi("orders", "Commerce Orders API", [ServiceApi.V1], global::Orders.Host.DiscoveredTypes.All);
    }

    private static CatalogSnapshot CreateCatalogSnapshot(IServiceProvider services)
    {
        var options = services.GetRequiredService<IOptions<CatalogOptions>>().Value;
        var result = CatalogSnapshot.Create(options);
        return result.IsError
            ? throw new InvalidOperationException(string.Join(' ', result.Errors.Select(static error => error.Description).ToArray()))
            : result.Value;
    }

    private static void ValidateCatalogConfigurationShape(IConfigurationSection catalog)
    {
        var errors = new List<string>();
        if (catalog.Value is not null)
        {
            errors.Add(catalog.Path + " must be an object, not a scalar value.");
        }
        else
        {
            var offers = catalog.GetSection("Offers");

            // JSON configuration represents an empty array as an empty-string value at the collection key.
            if (offers.Value is { Length: > 0 })
            {
                errors.Add(offers.Path + " must be a collection of objects, not a scalar value.");
            }
            else
            {
                foreach (var offer in offers.GetChildren())
                {
                    if (offer.Value is not null)
                    {
                        errors.Add(offer.Path + " must be an object, not a scalar value.");
                        continue;
                    }

                    var addOns = offer.GetSection("AddOns");
                    if (addOns.Value is { Length: > 0 })
                    {
                        errors.Add(addOns.Path + " must be a collection of objects, not a scalar value.");
                        continue;
                    }

                    foreach (var addOn in addOns.GetChildren().Where(static addOn => addOn.Value is not null))
                    {
                        errors.Add(addOn.Path + " must be an object, not a scalar value.");
                    }
                }
            }
        }

        if (errors.Count > 0)
        {
            throw new InvalidOperationException(string.Join(' ', errors));
        }
    }

    private static void AddIdentityServices(
        WebApplicationBuilder builder,
        (OrdersIdentityOptions Identity, Uri ServerUrl, IdentityTransport Transport) identity)
    {
        var options = identity.Identity;
        _ = builder.Services.AddFoundationKeycloakAdmin(
            new KeycloakAdminClientOptions
            {
                AuthServerUrl = identity.ServerUrl.AbsoluteUri,
                Realm = options.Realm,
                Resource = options.TenantReaderClientId,
                Credentials = new() { Secret = options.TenantReaderClientSecret },
            },
            identity.Transport);
        _ = builder.Services.AddKeycloakTenantStore();
        _ = builder.Services.AddCommerceOrdersServiceAuth(new CommerceAuthOptions
        {
            ServerUrl = identity.ServerUrl,
            Realm = options.Realm,
            PublicIssuer = ParseOptionalUri(options.PublicIssuer),
            Transport = identity.Transport,
            CustomerIssuer = ParseOptionalUri(options.CustomerIssuer),
            AdminServerUrl = ParseOptionalUri(options.AdminServerUrl),
            AdminRealm = NullIfBlank(options.AdminRealm),
            AdminIssuer = ParseOptionalUri(options.AdminIssuer),
            InternalClientIds = options.InternalClientIds is { Length: > 0 } ids && ids.All(static id => !string.IsNullOrWhiteSpace(id))
                ? [.. ids.Distinct(StringComparer.Ordinal)]
                : [.. CommerceAuthOptions.DefaultInternalClientIds],
        });
    }

    private static void AddLicensingServices(
        WebApplicationBuilder builder,
        (OrdersIdentityOptions Identity, Uri ServerUrl, IdentityTransport Transport) identity,
        CommerceLicensingSettings licensing)
    {
        var options = identity.Identity;
        _ = builder.Services.AddCommerceOrdersWorkloadCredentials(new CommerceAuthOptions
        {
            ServerUrl = identity.ServerUrl,
            Realm = options.Realm,
            PublicIssuer = string.IsNullOrWhiteSpace(options.PublicIssuer) ? null : new Uri(options.PublicIssuer, UriKind.Absolute),
            Transport = licensing.Transport,
            TokenEndpoint = licensing.TokenEndpoint,
            ClientId = licensing.ClientId,
            ClientSecret = licensing.ClientSecret,
            InternalClientIds = options.InternalClientIds is { Length: > 0 } ids && ids.All(static id => !string.IsNullOrWhiteSpace(id))
                ? [.. ids.Distinct(StringComparer.Ordinal)]
                : [.. CommerceAuthOptions.DefaultInternalClientIds],
        });
        _ = builder.Services.AddGrpcClient<LicensingRpc.Licensing.LicensingClient>(client => client.Address = licensing.GrpcAddress)
            .ConfigureChannel(channel => channel.MaxReceiveMessageSize = LicensingMaxReceiveBytes)
            .AddCommerceOperationCredentials(CommerceAuth.LicensingGrpcAudience, licensing.Transport);
        _ = builder.Services.AddScoped<ILicensingClient, LicensingClient>();
    }

    private static void AddMessaging(
        WebApplicationBuilder builder,
        IConfiguration configuration,
        Action<WolverineOptions>? configureWolverine)
    {
#if !COMMERCE_WOLVERINE_CODEGEN
        SharedKernel.Infrastructure.Messaging.GeneratedHandlerRegistry.Require(typeof(OrdersHost).Assembly, "Commerce static Wolverine registry invalid:");
#endif
        var writeConnection = configuration.GetConnectionString("orders")
            ?? throw new InvalidOperationException("ConnectionStrings:orders is required.");
        var rabbit = configuration.GetConnectionString("rabbitmq")
            ?? throw new InvalidOperationException("ConnectionStrings:rabbitmq is required.");
        var messagingSchema = OrdersMigrationRunner.ResolveSchema(configuration);
        _ = builder.Host.UseWolverine(options =>
        {
            options.ApplicationAssembly = typeof(OrdersHost).Assembly;
            options.ServiceName = typeof(OrdersHost).Assembly.GetName().Name!;
            options.AutoBuildMessageStorageOnStartup = AutoCreate.None;
            options.ConfigureOrdersMessaging(writeConnection, messagingSchema, new Uri(rabbit, UriKind.Absolute));
            options.Policies.Add(new OrdersLicenseStateHandlerPolicy());
            ConfigureCodeGeneration(options.CodeGeneration);
            _ = options.Services.Configure<JasperFxOptions>(jasperFx =>
            {
                ConfigureCodeGenerationProfile(jasperFx.Development);
                ConfigureCodeGenerationProfile(jasperFx.Production);
            });
            configureWolverine?.Invoke(options);
        });
    }

    private static void ConfigureCodeGeneration(GenerationRules rules)
    {
#if COMMERCE_WOLVERINE_CODEGEN
        rules.TypeLoadMode = TypeLoadMode.Dynamic;
        rules.SourceCodeWritingEnabled = true;
        rules.GeneratedCodeOutputPath = "Internal/Generated";
#else
        rules.TypeLoadMode = TypeLoadMode.Static;
        rules.SourceCodeWritingEnabled = false;
#endif
    }

    private static void ConfigureCodeGenerationProfile(Profile profile)
    {
#if COMMERCE_WOLVERINE_CODEGEN
        profile.GeneratedCodeMode = TypeLoadMode.Dynamic;
        profile.GeneratedCodeOutputPath = "Internal/Generated";
        profile.AssertAllPreGeneratedTypesExist = false;
#else
        profile.GeneratedCodeMode = TypeLoadMode.Static;
        profile.AssertAllPreGeneratedTypesExist = true;
#endif
    }

    private static void ConfigurePipeline(WebApplication app, ServiceListener httpListener, ServiceListener grpcListener)
    {
        _ = app.UseRouting();
        _ = app.Use(next => context =>
        {
            var isGrpc = context.GetEndpoint()?.Metadata.GetMetadata<GrpcMethodMetadata>() is not null;
            var path = context.Request.Path;
            if ((isGrpc || path.StartsWithSegments("/openapi", StringComparison.OrdinalIgnoreCase)
                    || path.StartsWithSegments("/v1", StringComparison.OrdinalIgnoreCase)
                    || path.StartsWithSegments("/internal/billing", StringComparison.OrdinalIgnoreCase))
                && !(isGrpc ? grpcListener : httpListener).Matches(context))
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return Task.CompletedTask;
            }

            return next(context);
        });
        _ = app.UseForwardedHeaders();
        _ = app.UsePublicOperationStatusPages();
        _ = app.UsePublicOperationExceptionHandling();
        _ = app.UseAuthentication();
        _ = app.UseAuthorization();
        _ = app.UseMiddleware<StaffGrantGuardMiddleware>();
        _ = app.UseMiddleware<OperationScopeMiddleware>();
        app.UseServiceApi(static options => options.AddSerializerContextsFromTeck_Cloud_Commerce_Orders_Host());
        app.MapFoundationHealth();
        _ = app.MapGrpcService<OrdersGrpcService>();
    }

    private static Uri? ParseOptionalUri(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : RequiredUri(value);

    private static Uri RequiredUri(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri)
            ? uri
            : throw new InvalidOperationException("CommerceOrders:Identity contains a malformed absolute URI.");

    private static string? NullIfBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
}
