//-:cnd:noEmit
using JasperFx;
using JasperFx.CodeGeneration;
using SharedKernel.Core.MultiTenancy;
using SharedKernel.Infrastructure.Hosting;
using SharedKernel.Infrastructure.Http;
using SharedKernel.Infrastructure.Messaging;
using SharedKernel.Infrastructure.MultiTenancy;
using Teck.Cloud.SampleDomain.SampleService.Application;
using Teck.Cloud.SampleDomain.SampleService.Application.Items.ReadModels;
using Teck.Cloud.SampleDomain.SampleService.Host.Composition;
using Teck.Cloud.SampleDomain.SampleService.Infrastructure;
using Teck.Cloud.SampleDomain.SampleService.Infrastructure.Database;
using Wolverine;

namespace Teck.Cloud.SampleDomain.SampleService.Host;

/// <summary>Composes SampleService without opening connections or applying migrations.</summary>
public static class SampleServiceHost
{
    /// <summary>Builds the configured application.</summary>
    /// <param name="args">Host configuration arguments.</param>
    /// <returns>The application ready to start.</returns>
    /// <exception cref="InvalidOperationException">A required setting is missing.</exception>
    public static WebApplication Build(string[] args) => Build(args, configureServices: null, configureWolverine: null);

    /// <summary>Builds the configured application with an isolated test hook for replacing foundational services.</summary>
    /// <param name="args">Host configuration arguments.</param>
    /// <param name="configureServices">An optional final registration callback used by isolated tests.</param>
    /// <returns>The application ready to start.</returns>
    /// <exception cref="InvalidOperationException">A required setting is missing.</exception>
    public static WebApplication Build(string[] args, Action<IServiceCollection>? configureServices) =>
        Build(args, configureServices, configureWolverine: null);

    /// <summary>Builds the configured application with isolated service and pre-build Wolverine hooks.</summary>
    /// <param name="args">Host configuration arguments.</param>
    /// <param name="configureServices">An optional final registration callback used by isolated tests.</param>
    /// <param name="configureWolverine">An optional pre-build Wolverine configuration callback used by isolated tests.</param>
    /// <returns>The application ready to start.</returns>
    /// <exception cref="InvalidOperationException">A required setting is missing.</exception>
    public static WebApplication Build(
        string[] args,
        Action<IServiceCollection>? configureServices,
        Action<WolverineOptions>? configureWolverine)
    {
        var builder = WebApplication.CreateBuilder(args);
        builder.AddFoundationHost();
        var config = builder.Configuration;
        var write = config.GetConnectionString("SampleServiceWrite")
            ?? throw new InvalidOperationException("ConnectionStrings:SampleServiceWrite is required.");
        var rabbit = config.GetConnectionString("rabbitmq")
            ?? throw new InvalidOperationException("ConnectionStrings:rabbitmq is required.");
        _ = builder.Services.AddSampleServiceApplication();
        _ = builder.Services.AddSampleServiceInfrastructure(write, config.GetConnectionString("SampleServiceRead"));
        builder.Services.AddSampleServiceIdentity(config);
        _ = builder.Services.AddPublicProblemContract<SampleServicePublicProblemContract>();
#if SERVICE_HTTP
        builder.Services.AddServiceApi("serviceSlug", "SampleService API", [ServiceApi.V1], global::SampleService.Host.DiscoveredTypes.All);
#else
        builder.Services.AddServiceApi("serviceSlug", "SampleService API", [ServiceApi.V1]);
#endif
        _ = builder.UseWolverine(options =>
        {
            options.ApplicationAssembly = typeof(SampleServiceHost).Assembly;
            options.ServiceName = typeof(SampleServiceHost).Assembly.GetName().Name!;
            options.AutoBuildMessageStorageOnStartup = AutoCreate.None;
            _ = options.Discovery.IncludeAssembly(typeof(SampleServiceItemReadModel).Assembly);
            _ = options.CodeGeneration.AlwaysUseServiceLocationFor<ITenantDirectory>();
            options.UseRequiredRabbitMq(new Uri(rabbit, UriKind.Absolute));
            options.UseFoundationMessaging<SampleServiceWriteDbContext>(write, PersistenceExtensions.MessagingSchema);
#if GENERATE_HANDLERS
            options.CodeGeneration.TypeLoadMode = TypeLoadMode.Dynamic;
            options.CodeGeneration.SourceCodeWritingEnabled = true;
            options.CodeGeneration.GeneratedCodeOutputPath = "Internal/Generated";
#else
            options.CodeGeneration.TypeLoadMode = TypeLoadMode.Static;
            options.CodeGeneration.SourceCodeWritingEnabled = false;
#endif
            _ = options.Services.Configure<JasperFxOptions>(settings =>
            {
                ConfigureProfile(settings.Development);
                ConfigureProfile(settings.Production);
            });
            configureWolverine?.Invoke(options);
        });
        configureServices?.Invoke(builder.Services);

        var app = builder.Build();
        _ = app.UseRouting();
        _ = app.UsePublicOperationStatusPages();
        _ = app.UsePublicOperationExceptionHandling();
        _ = app.UseAuthentication();
        _ = app.UseAuthorization();
        _ = app.UseMiddleware<OperationScopeMiddleware>();
#if SERVICE_HTTP
        app.UseServiceApi(static options => global::Teck_Cloud_SampleDomain_SampleService_Host.FastEndpointsSerializerExtensions.AddSerializerContextsFromTeck_Cloud_SampleDomain_SampleService_Host(options));
#else
        app.UseServiceApi();
#endif
        app.MapFoundationHealth();
        return app;
    }

    private static void ConfigureProfile(Profile profile)
    {
#if GENERATE_HANDLERS
        profile.GeneratedCodeMode = TypeLoadMode.Dynamic;
        profile.GeneratedCodeOutputPath = "Internal/Generated";
        profile.AssertAllPreGeneratedTypesExist = false;
#else
        profile.GeneratedCodeMode = TypeLoadMode.Static;
        profile.AssertAllPreGeneratedTypesExist = true;
#endif
    }
}
