using System.Net;
#if !COMMERCE_WOLVERINE_CODEGEN
using System.Reflection;
#endif
using FastEndpoints;
using FastEndpoints.Swagger;
using Grpc.AspNetCore.Server;
using JasperFx;
using JasperFx.CodeGeneration;
using Keycloak.AuthServices.Sdk.Kiota;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.EntityFrameworkCore;
using SharedKernel.Core.MultiTenancy;
using SharedKernel.Infrastructure.Auth;
using SharedKernel.Infrastructure.Hosting;
using SharedKernel.Infrastructure.Messaging;
using SharedKernel.Infrastructure.MultiTenancy;
using SharedKernel.Persistence.Caching;
using SharedKernel.Persistence.Database;
using Teck.Cloud.Commerce.Contracts;
using Teck.Cloud.Commerce.Orders.Application;
using Teck.Cloud.Commerce.Orders.Application.Orders.Settings;
using Teck.Cloud.Commerce.Orders.Host.Composition;
using Teck.Cloud.Commerce.Orders.Host.Grpc;
using Teck.Cloud.Commerce.Orders.Host.Http;
using Teck.Cloud.Commerce.Orders.Host.Workers;
using Teck.Cloud.Commerce.Orders.Infrastructure;
using Teck.Cloud.Commerce.Orders.Infrastructure.Clients.Placement;
using Teck.Cloud.Commerce.Orders.Infrastructure.Clients.Stripe;
using Teck.Cloud.Commerce.Orders.Infrastructure.Database;
using Wolverine;
using Wolverine.RabbitMQ;
#if !COMMERCE_WOLVERINE_CODEGEN
using Wolverine.Runtime.Handlers;
#endif
using LicensingV2 = Teck.Cloud.Commerce.Licensing.V2;

namespace Teck.Cloud.Commerce.Orders.Host;

/// <summary>Host composition for the Orders service.</summary>
public static class OrdersHost
{
    private const int LicensingMaxReceiveBytes = 16 * 1024 * 1024;

#if !COMMERCE_WOLVERINE_CODEGEN
    private const string GeneratedRegistryDiagnosticPrefix = "Commerce static Wolverine registry invalid:";
#endif

    /// <summary>Builds the service host without starting it.</summary>
    /// <param name="args">Process arguments.</param>
    /// <returns>The composed application.</returns>
    /// <exception cref="InvalidOperationException">A required host setting is missing or unsafe.</exception>
    public static WebApplication Build(string[] args) => Build(args, configureServices: null);

    /// <summary>Builds the service host with an isolated test hook for replacing foundational services.</summary>
    /// <param name="args">Process arguments.</param>
    /// <param name="configureServices">An optional final registration callback used by isolated tests.</param>
    /// <returns>The composed application.</returns>
    /// <exception cref="InvalidOperationException">A required host setting is missing or unsafe.</exception>
    public static WebApplication Build(string[] args, Action<IServiceCollection>? configureServices)
    {
        var builder = WebApplication.CreateBuilder(args);
        var configuration = builder.Configuration;
        var section = configuration.GetSection("CommerceOrders");
        var identity = ReadIdentity(section, builder.Environment);
        var licensing = CommerceLicensingSettings.Load(section, builder.Environment);
        var serviceTransport = ReadCommerceTransport(configuration, builder.Environment);
        var listeners = ConfigureListeners(builder, section, serviceTransport);
        AddHostServices(builder, configuration, section, identity, licensing);
        configureServices?.Invoke(builder.Services);
        var app = builder.Build();
        ConfigurePipeline(app, listeners.Http, listeners.Grpc);
        return app;
    }

    /// <summary>Applies service-owned migrations and exits without starting the host.</summary>
    /// <param name="args">Process arguments.</param>
    /// <returns>The migration task.</returns>
    public static async Task MigrateAsync(string[] args)
    {
        var app = Build(args);
        await using (app.ConfigureAwait(false))
        {
            await ApplyMigrationsAsync(app.Services, app.Lifetime.ApplicationStopping).ConfigureAwait(false);
        }
    }

    private static (OrdersIdentityOptions Identity, Uri ServerUrl, IdentityTransport Transport) ReadIdentity(
        IConfigurationSection section,
        IHostEnvironment environment)
    {
        var identity = section.GetSection("Identity").Get<OrdersIdentityOptions>()
            ?? throw new InvalidOperationException("CommerceOrders:Identity is required.");
        var transport = Enum.TryParse<IdentityTransport>(identity.Transport, ignoreCase: true, out var parsed) && Enum.IsDefined(parsed)
            ? parsed
            : throw new InvalidOperationException("CommerceOrders:Identity:Transport must be Https, AmbientMesh or IsolatedDevelopment.");
        var serverUrl = ParseDestination(identity.ServerUrl, "CommerceOrders:Identity:ServerUrl", transport, environment, allowAmbientCleartext: true);
        _ = ParseOptionalDestination(identity.PublicIssuer, "CommerceOrders:Identity:PublicIssuer", transport, environment, allowAmbientCleartext: true);
        _ = ParseOptionalDestination(identity.CustomerIssuer, "CommerceOrders:Identity:CustomerIssuer", transport, environment, allowAmbientCleartext: true);
        _ = ParseOptionalDestination(identity.AdminServerUrl, "CommerceOrders:Identity:AdminServerUrl", transport, environment, allowAmbientCleartext: true);
        _ = ParseOptionalDestination(identity.AdminIssuer, "CommerceOrders:Identity:AdminIssuer", transport, environment, allowAmbientCleartext: true);
        return !string.IsNullOrWhiteSpace(identity.Realm) && !string.IsNullOrWhiteSpace(identity.TenantReaderClientSecret)
            ? (identity, serverUrl, transport)
            : throw new InvalidOperationException("CommerceOrders:Identity requires ServerUrl, Realm and TenantReaderClientSecret.");
    }

    private static IdentityTransport ReadCommerceTransport(ConfigurationManager configuration, IHostEnvironment environment) =>
        configuration["Commerce:ServiceTransport"] switch
        {
            null => IdentityTransport.Https,
            var value when string.Equals(value, "Https", StringComparison.OrdinalIgnoreCase) => IdentityTransport.Https,
            var value when string.Equals(value, "IsolatedDevelopment", StringComparison.OrdinalIgnoreCase)
                && IsTestingOrDevelopment(environment.EnvironmentName) => IdentityTransport.IsolatedDevelopment,
            _ => throw new InvalidOperationException("Commerce:ServiceTransport must be Https, or IsolatedDevelopment in Testing or Development."),
        };

    private static (ListenEndpoint Http, ListenEndpoint Grpc) ConfigureListeners(
        WebApplicationBuilder builder,
        IConfigurationSection section,
        IdentityTransport transport)
    {
        var listen = section.GetSection("Listen").Get<OrdersListenOptions>() ?? new OrdersListenOptions();
        var grpc = ParseListen(listen.GrpcUrl, "CommerceOrders:Listen:GrpcUrl", transport, builder.Environment);
        var http = ParseListen(listen.HttpUrl, "CommerceOrders:Listen:HttpUrl", transport, builder.Environment);
        if (grpc.Port == http.Port)
        {
            throw new InvalidOperationException("gRPC and HTTP endpoints require distinct ports.");
        }

        _ = builder.WebHost.ConfigureKestrel(options =>
        {
            options.Listen(grpc.Address, grpc.Port, endpoint =>
            {
                endpoint.Protocols = HttpProtocols.Http2;
                if (!grpc.Cleartext)
                {
                    _ = endpoint.UseHttps();
                }
            });
            options.Listen(http.Address, http.Port, endpoint =>
            {
                endpoint.Protocols = HttpProtocols.Http1;
                if (!http.Cleartext)
                {
                    _ = endpoint.UseHttps();
                }
            });
        });

        return (http, grpc);
    }

    private static void AddHostServices(
        WebApplicationBuilder builder,
        IConfiguration configuration,
        IConfigurationSection section,
        (OrdersIdentityOptions Identity, Uri ServerUrl, IdentityTransport Transport) identity,
        CommerceLicensingSettings licensing)
    {
        builder.AddFoundationHost();
        _ = builder.Services.Configure<ForwardedHeadersOptions>(options =>
            options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto);
        _ = builder.Services.AddPersistenceFoundation();
        AddOrdersServices(builder, configuration, section);
        AddIdentityServices(builder, identity);
        AddLicensingServices(builder, identity, licensing);
        AddMessaging(builder, configuration, section);

        // Start Wolverine before workers can claim durable work and dispatch commands.
        _ = builder.Services.AddHostedService<PlacementProbeWorker>();
        _ = builder.Services.AddHostedService<ProviderReconciliationWorker>();
    }

    private static void AddOrdersServices(WebApplicationBuilder builder, IConfiguration configuration, IConfigurationSection section)
    {
        _ = builder.Services.AddOrdersApplication();
        _ = builder.Services.AddOrdersInfrastructure(configuration);
        _ = builder.Services.Configure<CatalogOptions>(section.GetSection("Catalog"));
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

        // Commerce HTTP endpoints live only in this assembly; never scan unrelated loaded assemblies.
        _ = builder.Services.AddFastEndpoints(options =>
        {
            options.Assemblies = [typeof(OrdersHost).Assembly];
            options.DisableAutoDiscovery = true;
        });

        // The owning host publishes its own versioned document for the Admin catalogue.
        _ = builder.Services.SwaggerDocument(options =>
        {
            options.ExcludeNonFastEndpoints = true;
            options.DocumentSettings = settings =>
            {
                settings.DocumentName = "orders-v1";
                settings.Title = "Commerce Orders API";
                settings.Version = "1.0.0";
                settings.PostProcess = document =>
                {
                    document.ExtensionData ??= new Dictionary<string, object?>(StringComparer.Ordinal);
                    document.ExtensionData["x-teck-document-id"] = "orders-v1";
                };
            };
        });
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
        _ = builder.Services.AddGrpcClient<LicensingV2.Licensing.LicensingClient>(client => client.Address = licensing.GrpcAddress)
            .ConfigureChannel(channel => channel.MaxReceiveMessageSize = LicensingMaxReceiveBytes)
            .AddCommerceOperationCredentials(CommerceAuth.LicensingGrpcAudience, licensing.Transport);
        _ = builder.Services.AddScoped<CommerceLicenseResolver>();
    }

    private static void AddMessaging(WebApplicationBuilder builder, IConfiguration configuration, IConfigurationSection section)
    {
#if !COMMERCE_WOLVERINE_CODEGEN
        RequireGeneratedHandlerRegistry();
#endif
        var writeConnection = configuration.GetConnectionString("orders")
            ?? throw new InvalidOperationException("ConnectionStrings:orders is required.");
        var rabbit = configuration.GetConnectionString("rabbitmq")
            ?? throw new InvalidOperationException("ConnectionStrings:rabbitmq is required.");
        var messagingSchema = section["MessagingSchema"] ?? "orders_messaging";
        _ = builder.Host.UseWolverine(options =>
        {
            options.ApplicationAssembly = typeof(OrdersHost).Assembly;
            options.UseFoundationMessaging<OrdersWriteDbContext>(writeConnection, messagingSchema);
            _ = options.CodeGeneration.AlwaysUseServiceLocationFor<ITenantDirectory>();
            options.UseRequiredRabbitMq(new Uri(rabbit, UriKind.Absolute));
            options.RouteJsonIntegrationEvent<LicenseDesiredEvent>(CommerceMessaging.LicenseDesired);
            _ = options.ListenToRabbitQueue(CommerceMessaging.LicenseState);
            _ = options.Discovery.IncludeAssembly(typeof(Teck.Cloud.Commerce.Orders.Application.Orders.EventHandlers.IntegrationEvents.LicenseStateHandler).Assembly);
            _ = options.Discovery.IncludeAssembly(typeof(LicenseDesiredEvent).Assembly);
            ConfigureCodeGeneration(options.CodeGeneration);
            _ = options.Services.Configure<JasperFxOptions>(jasperFx =>
            {
                ConfigureCodeGenerationProfile(jasperFx.Development);
                ConfigureCodeGenerationProfile(jasperFx.Production);
            });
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

#if !COMMERCE_WOLVERINE_CODEGEN
    /// <summary>Fails a normal build before Wolverine unless the committed generated registry is loadable.</summary>
    /// <exception cref="InvalidOperationException">The generated registry is missing, ambiguous or malformed.</exception>
    private static void RequireGeneratedHandlerRegistry()
    {
        var assembly = typeof(OrdersHost).Assembly;
        var assemblyName = assembly.GetName().Name ?? nameof(OrdersHost);
        string? problem;
        try
        {
            problem = FindGeneratedRegistryProblem(assembly);
        }
        catch (Exception exception)
        {
            throw new InvalidOperationException(GeneratedRegistryDiagnosticPrefix + " " + assemblyName, exception);
        }

        if (problem is not null)
        {
            throw new InvalidOperationException(GeneratedRegistryDiagnosticPrefix + " " + assemblyName + ": " + problem);
        }
    }

    private static string? FindGeneratedRegistryProblem(Assembly assembly)
    {
        var candidates = assembly.ExportedTypes
            .Where(type => type is { IsClass: true, IsAbstract: false } && typeof(HandlerRegistry).IsAssignableFrom(type))
            .ToArray();
        if (candidates.Length == 0)
        {
            return "no generated HandlerRegistry type is exported";
        }

        if (candidates.Length > 1)
        {
            return "more than one generated HandlerRegistry type is exported";
        }

        var registryType = candidates[0];
        if (!string.Equals(registryType.Name, HandlerRegistry.GeneratedTypeName, StringComparison.Ordinal))
        {
            return "the exported HandlerRegistry type is not named " + HandlerRegistry.GeneratedTypeName;
        }

        var constructor = registryType.GetConstructor(Type.EmptyTypes);
        return constructor?.Invoke(parameters: null) switch
        {
            null => "the generated HandlerRegistry type has no public parameterless constructor",
            HandlerRegistry registry when registry.HandlerTypes() is not { Length: > 0 } => "the generated HandlerRegistry declares no handler types",
            HandlerRegistry registry when registry.MessageTypes() is null => "the generated HandlerRegistry returns null message types",
            _ => null,
        };
    }
#endif

    private static void ConfigurePipeline(WebApplication app, ListenEndpoint httpListener, ListenEndpoint grpcListener)
    {
        _ = app.UseRouting();
        _ = app.Use(next => context =>
        {
            var isGrpc = context.GetEndpoint()?.Metadata.GetMetadata<GrpcMethodMetadata>() is not null;
            var path = context.Request.Path;
            if ((isGrpc || path.StartsWithSegments("/openapi", StringComparison.OrdinalIgnoreCase)
                    || path.StartsWithSegments("/v1", StringComparison.OrdinalIgnoreCase)
                    || path.StartsWithSegments("/internal/billing", StringComparison.OrdinalIgnoreCase))
                && !IsListenerConnection(context, isGrpc ? grpcListener : httpListener))
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return Task.CompletedTask;
            }

            return next(context);
        });
        _ = app.UseForwardedHeaders();
        _ = app.UseAuthentication();
        _ = app.UseAuthorization();
        _ = app.UseMiddleware<OperationScopeMiddleware>();
        _ = app.UseFastEndpoints(config => config.Errors.UseProblemDetails());
        _ = app.UseOpenApi(options => options.Path = "/openapi/{documentName}.json");
        app.MapFoundationHealth();
        _ = app.MapGrpcService<OrdersV2GrpcService>();
        app.MapOrdersWebhook();
    }

    private static bool IsListenerConnection(HttpContext context, ListenEndpoint listener)
    {
        var connection = context.Connection;
        return connection.LocalIpAddress is { } localAddress
            && connection.LocalPort == listener.Port
            && NormalizeAddress(localAddress).Equals(NormalizeAddress(listener.Address))
            && (listener.Cleartext
                ? connection.RemoteIpAddress is { } remote && IsCommerceLoopback(NormalizeAddress(remote))
                : context.Features.Get<ITlsHandshakeFeature>() is not null);
    }

    private static bool IsCommerceLoopback(IPAddress address) =>
        address.Equals(IPAddress.Loopback) || address.Equals(IPAddress.IPv6Loopback);

    private static IPAddress NormalizeAddress(IPAddress address) =>
        address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    private static async Task ApplyMigrationsAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        var scope = services.CreateAsyncScope();
        try
        {
            var context = scope.ServiceProvider.GetRequiredService<OrdersWriteDbContext>();
            await context.Database.MigrateAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await scope.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static ListenEndpoint ParseListen(
        string value,
        string key,
        IdentityTransport transport,
        IHostEnvironment environment)
    {
        var uri = ParseProtectedUri(value, key);
        var cleartext = string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.Ordinal);
        if (!cleartext && !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(key + " must be an absolute HTTP or HTTPS URL.");
        }

        if (cleartext)
        {
            RequireIsolatedLoopback(uri, key, transport, environment);
            var httpPrefix = Uri.UriSchemeHttp + Uri.SchemeDelimiter;
            if (!uri.OriginalString.StartsWith(httpPrefix + "127.0.0.1:", StringComparison.OrdinalIgnoreCase)
                && !uri.OriginalString.StartsWith(httpPrefix + "[::1]:", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(key + " must bind 127.0.0.1 or ::1 for isolated Commerce cleartext.");
            }
        }

        return uri.Port != 0
            && IPAddress.TryParse(uri.Host, out var address)
            && !NormalizeAddress(address).Equals(IPAddress.Any)
            && !address.Equals(IPAddress.IPv6Any)
                ? new ListenEndpoint(uri, address, uri.Port, cleartext)
                : throw new InvalidOperationException(key + " must bind a specific IP address on a nonzero port, never a DNS name or wildcard.");
    }

    private static Uri ParseDestination(
        string value,
        string key,
        IdentityTransport transport,
        IHostEnvironment environment,
        bool allowAmbientCleartext)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        var uri = ParseProtectedUri(value, key);
        if (string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal))
        {
            return uri;
        }

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(key + " must be an absolute HTTP or HTTPS URL.");
        }

        if (allowAmbientCleartext && transport == IdentityTransport.AmbientMesh)
        {
            return uri;
        }

        RequireIsolatedLoopback(uri, key, transport, environment);
        return uri;
    }

    private static Uri? ParseOptionalDestination(
        string? value,
        string key,
        IdentityTransport transport,
        IHostEnvironment environment,
        bool allowAmbientCleartext) =>
        string.IsNullOrWhiteSpace(value)
            ? null
            : ParseDestination(value, key, transport, environment, allowAmbientCleartext);

    private static void RequireIsolatedLoopback(
        Uri uri,
        string key,
        IdentityTransport transport,
        IHostEnvironment environment)
    {
        if (!transport.Equals(IdentityTransport.IsolatedDevelopment)
            || !IsTestingOrDevelopment(environment.EnvironmentName)
            || uri.IsDefaultPort
            || !IPAddress.TryParse(uri.Host, out var address)
            || !IPAddress.IsLoopback(address))
        {
            throw new InvalidOperationException(
                key + " may use cleartext HTTP only as a literal loopback address on an explicit port under IsolatedDevelopment in Testing or Development.");
        }
    }

    private static Uri ParseProtectedUri(string value, string key) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri)
        && uri.UserInfo.Length == 0
        && uri.Query.Length == 0
        && uri.Fragment.Length == 0
            ? uri
            : throw new InvalidOperationException(key + " must be an absolute URI without user info, query or fragment.");

    private static bool IsTestingOrDevelopment(string environmentName) =>
        string.Equals(environmentName, "Testing", StringComparison.OrdinalIgnoreCase)
        || string.Equals(environmentName, Environments.Development, StringComparison.OrdinalIgnoreCase);

    private static Uri? ParseOptionalUri(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : RequiredUri(value);

    private static Uri RequiredUri(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri)
            ? uri
            : throw new InvalidOperationException("CommerceOrders:Identity contains a malformed absolute URI.");

    private static string? NullIfBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

    private sealed record ListenEndpoint(Uri Url, IPAddress Address, int Port, bool Cleartext);
}
