using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Teck.Cloud.AppHost.Commerce;

namespace Teck.Cloud.AppHost;

internal static class CommerceDevelopment
{
    internal static void AddCommerceApplications(this IDistributedApplicationBuilder builder, IResourceBuilder<IResourceWithConnectionString> redis, Preview? preview = null)
    {
        var src = Path.GetFullPath(Path.Combine(builder.AppHostDirectory, "../.."));
        IResourceBuilder<Aspire.Hosting.Dotnet.DotnetProjectResource> Service(string name, string project)
        {
            return builder.AddDotnetProject(name, Path.Combine(src, "services", project), options =>
            {
                options.ExcludeLaunchProfile = true;
                options.ExcludeKestrelEndpoints = true;
            }).WithExplicitStart();
        }

        const string ordersPath = "commerce/orders/Orders.Host/Orders.Host.csproj";
        const string licensingPath = "commerce/licensing/Licensing.Host/Licensing.Host.csproj";
        var ordersMigration = Service("orders-migrate", ordersPath).WithArgs("--migrate");
        var licensingMigration = Service("licensing-migrate", licensingPath).WithArgs("--migrate");
        var orders = Service("orders", ordersPath).WithReference(redis).WaitForCompletion(ordersMigration)
            .WithHttpEndpoint(name: "http", isProxied: false)
            .WithHttpEndpoint(name: "grpc", isProxied: false);
        _ = Service("licensing", licensingPath).WithReference(redis).WaitForCompletion(licensingMigration)
            .WithHttpEndpoint(name: "grpc", isProxied: false);

        AddEdge("storefront", "customer-gateway", "CustomerGateway.Host");
        AddEdge("admin", "admin-gateway", "AdminGateway.Host");

        if (preview is not null)
        {
            _ = builder.CreateResourceBuilder(builder.Resources.Single(r => string.Equals(r.Name, "keycloak", StringComparison.Ordinal)))
                .WithUrlForEndpoint("https", url => url.Url = preview.Identity);
        }

        void AddEdge(string name, string gateway, string project)
        {
            var edge = Service(gateway, $"gateway/{gateway}/{project}/{project}.csproj")
                .WithHttpsEndpoint(name: "https", isProxied: false).WaitFor(orders);
            _ = edge.WithUrlForEndpoint("https", url =>
            {
                url.Url = (preview?.Origin(gateway)
                    ?? url.Url.Replace("localhost", "127.0.0.1", StringComparison.Ordinal).TrimEnd('/')) + "/scalar/";
                url.DisplayText = "Scalar";
            });

            var appPath = Path.Combine(src, "apps", name);
            var migration = builder.AddExecutable(name + "-migrate", "bun", appPath, "run", "db:migrate:auth").WithExplicitStart();
            _ = builder.AddExecutable(name, "bun", appPath, "run", "dev", "--hostname", "127.0.0.1")
                .WithHttpEndpoint(name: "http", env: "PORT", isProxied: false)
                .WithUrlForEndpoint("http", url => url.Url = preview?.Origin(name)
                    ?? url.Url.Replace("localhost", "127.0.0.1", StringComparison.Ordinal))
                .WaitFor(edge).WaitForCompletion(migration).WithExplicitStart();
        }
    }

    internal static async Task RunAsync(IDistributedApplicationBuilder builder)
    {
        var directory = Directory.CreateTempSubdirectory("teck-commerce-");
        try
        {
            await RunAsync(builder, directory.FullName).ConfigureAwait(false);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    internal static RunSettings ConfigureResources(IDistributedApplicationBuilder builder, string directory, Preview? preview)
    {
        var settings = new RunSettings(
            directory,
            string.Empty,
            omitTrust: false,
            interactive: true,
            requireMfa: builder.Configuration.GetValue("Commerce:RequireMfa", defaultValue: preview is { IsManagedWarp: false }),
            preview: preview);
        Realms.Write(directory, settings);
        CommerceInfrastructure.AddDependencies(builder, directory, preview?.ImageTag);
        builder.AddCommerceApplications(builder.AddFoundationRedisSentinel(), preview);
        settings.Attach(builder);
        return settings;
    }

    private static async Task RunAsync(IDistributedApplicationBuilder builder, string directory)
    {
        using var sandbox = StripeSandbox.FromConfiguration(builder.Configuration);
        var preview = Preview.FromEnvironment();
        using var development = DevelopmentCertificate();
        using var paymentCertificate = RunCertificates.Create(directory, development, preview);
        var settings = ConfigureResources(builder, directory, preview);

        using var handler = new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false };
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };
        var provider = new Provider(settings, http);
        var payment = CreatePaymentApp(development, settings, sandbox is null ? provider : null);
        await using var paymentLifetime = payment.ConfigureAwait(false);
        await payment.StartAsync(CancellationToken.None).ConfigureAwait(false);
        settings.Payment = payment.Urls.Single();
        settings.Control = preview?.Origin("admin") ?? settings.Payment;
        AddDashboardActions(builder, settings, sandbox is null ? provider : null);

        var app = builder.Build();
        await using var lifetime = app.ConfigureAwait(false);
        await app.StartAsync(payment.Lifetime.ApplicationStopping).ConfigureAwait(false);
        try
        {
            using var setup = CancellationTokenSource.CreateLinkedTokenSource(app.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping);
            setup.CancelAfter(TimeSpan.FromMinutes(10));
            var token = setup.Token;
            await app.ResourceNotifications.WaitForResourceAsync("keycloak", KnownResourceStates.Running, token).ConfigureAwait(false);
            settings.Resolve((name, endpoint) => builder.Resources.OfType<IResourceWithEndpoints>()
                .Single(resource => string.Equals(resource.Name, name, StringComparison.Ordinal)).GetEndpoint(endpoint).Port);
            preview?.Register(settings, directory);
            await Readiness.DiscoveryAsync(http, settings, token).ConfigureAwait(false);
            await Realms.ProvisionAsync(settings, token).ConfigureAwait(false);
            settings.Configure();

            if (sandbox is not null)
            {
                await sandbox.StartAsync(settings, builder.AppHostDirectory, preview?.Origin("storefront") ?? settings.Payment, payment.Lifetime.StopApplication, token).ConfigureAwait(false);
            }

            await Provisioning.InitializeAsync(settings, (_, ct) => Task.WhenAll(StartAsync(app, "orders-migrate", ct), StartAsync(app, "licensing-migrate", ct)), token).ConfigureAwait(false);
            await Task.WhenAll(StartAsync(app, "orders", token), StartAsync(app, "licensing", token)).ConfigureAwait(false);
            await Task.WhenAll(
                Readiness.BackendAsync(http, settings, "orders", negative: false, token),
                Readiness.BackendAsync(http, settings, "licensing", negative: false, token)).ConfigureAwait(false);

            // The first GET compiles each Next.js page. Use the bounded setup token for
            // that cold start without changing the timeout for API and gateway probes.
            using var pages = new HttpClient(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
            await ManageEdgesAsync(app, settings, http, pages, preview, payment.Lifetime.ApplicationStopping, token).ConfigureAwait(false);
        }
        finally
        {
            await app.StopAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }

    private static async Task ManageEdgesAsync(DistributedApplication app, RunSettings settings, HttpClient http, HttpClient pages, Preview? preview, CancellationToken token, CancellationToken setup)
    {
        if (Environment.GetEnvironmentVariable("TECK_COMMERCE_CONTROL") is not { Length: > 0 } control)
        {
            await Task.WhenAll(StartEdgeAsync(app, settings, http, pages, "storefront", "customer-gateway", setup), StartEdgeAsync(app, settings, http, pages, "admin", "admin-gateway", setup)).ConfigureAwait(false);
            ShowEndpoints(settings);
            preview?.Ready();
            await app.WaitForShutdownAsync(token).ConfigureAwait(false);
            return;
        }

        using var lifetimeToken = CancellationTokenSource.CreateLinkedTokenSource(
            app.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping,
            token);
        preview?.Ready();
        await File.WriteAllTextAsync(Path.Combine(control, "backend.ready"), "ready", token).ConfigureAwait(false);
        await Task.WhenAll(
            ManageEdgeAsync("admin", "admin-gateway"),
            ManageEdgeAsync("storefront", "customer-gateway")).ConfigureAwait(false);

        async Task ManageEdgeAsync(string name, string gateway)
        {
            await EdgeLifetime.RunAsync(
                control,
                name,
                settings.BrowserOrigin(name),
                (migrate, ct) => StartEdgeAsync(app, settings, http, pages, name, gateway, ct, migrate),
                async ct =>
                {
                    foreach (var resource in new[] { name, gateway })
                    {
                        var result = await app.ResourceCommands.ExecuteCommandAsync(resource, KnownResourceCommands.StopCommand, ct).ConfigureAwait(false);
                        if (!result.Success)
                        {
                            throw new InvalidOperationException("Failed to stop " + resource);
                        }
                    }
                },
                lifetimeToken.Token).ConfigureAwait(false);
        }
    }

    private static async Task StartEdgeAsync(DistributedApplication app, RunSettings settings, HttpClient http, HttpClient pages, string name, string gateway, CancellationToken token, bool migrate = true)
    {
        await Task.WhenAll(StartAsync(app, gateway, token), migrate ? StartAsync(app, name + "-migrate", token) : Task.CompletedTask).ConfigureAwait(false);
        await Readiness.WebAsync(http, settings.Origin(gateway, "https"), "/health/ready", token).ConfigureAwait(false);
        await StartAsync(app, name, token).ConfigureAwait(false);
        await Readiness.WebAsync(pages, settings.Origin(name), "/sign-in", token).ConfigureAwait(false);
    }

    private static void AddDashboardActions(IDistributedApplicationBuilder builder, RunSettings settings, Provider? provider)
    {
        _ = builder.AddParameter("commerce-password", settings.Secret("user"), secret: true);
        _ = builder.AddParameter("keycloak-password", settings.Secret("bootstrap"), secret: true);
        if (settings.RequireMfa)
        {
            _ = builder.CreateResourceBuilder(builder.Resources.Single(r => string.Equals(r.Name, "admin", StringComparison.Ordinal)))
                .WithUrl(settings.Control + "/enroll", "Enroll staff MFA");
        }

        _ = builder.CreateResourceBuilder(builder.Resources.Single(r => string.Equals(r.Name, "orders", StringComparison.Ordinal)))
            .WithCommand("bind-placement", "Bind approved local placements", async context =>
            {
                var count = provider is null
                    ? await Provisioning.BindApprovedSandboxAsync(settings, context.CancellationToken).ConfigureAwait(false)
                    : await provider.BindApprovedAsync(context.CancellationToken).ConfigureAwait(false);
                return CommandResults.Success($"Approved placements bound: {count.ToString(System.Globalization.CultureInfo.InvariantCulture)}");
            });
    }

    private static async Task StartAsync(DistributedApplication app, string name, CancellationToken token)
    {
        Console.WriteLine("Commerce starting " + name);
        var result = await app.ResourceCommands.ExecuteCommandAsync(name, KnownResourceCommands.StartCommand, token).ConfigureAwait(false);
        if (!result.Success)
        {
            throw new InvalidOperationException("Failed to start " + name);
        }

        if (name.EndsWith("-migrate", StringComparison.Ordinal))
        {
            var completed = await app.ResourceNotifications.WaitForResourceAsync(name, e => e.Snapshot.ExitCode.HasValue, token).ConfigureAwait(false);
            if (completed.Snapshot.ExitCode != 0)
            {
                throw new InvalidOperationException("Migration failed for " + name);
            }
        }
    }

    private static void ShowEndpoints(RunSettings settings)
    {
        foreach (var (tier, tenant) in settings.Tenants)
        {
            Console.WriteLine($"Commerce {tier}: tenant {tenant:D}, placement {settings.Placements[tier]:D}");
        }

        Console.WriteLine("Storefront " + settings.Origin("storefront") + " | Admin " + settings.Origin("admin") + " | Keycloak " + settings.Keycloak);
    }

    private static WebApplication CreatePaymentApp(X509Certificate2 development, RunSettings settings, Provider? provider)
    {
        var web = WebApplication.CreateSlimBuilder();
        _ = web.Logging.ClearProviders();
        _ = web.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0, listen => listen.UseHttps(development)));
        var payment = web.Build();
        if (provider is null)
        {
            _ = payment.MapGet("/orders/{orderId:guid}", (Guid orderId) =>
                Results.Redirect(settings.BrowserOrigin("storefront") + "/orders/" + orderId.ToString("D")));
        }
        else
        {
            provider.Map(payment);
        }

        if (settings.RequireMfa)
        {
            // Keycloak requires OTP enrollment before the admin client's step-up flow.
            // Never redeem the authorization code returned to this local callback.
            _ = payment.MapGet("/enroll", () => Results.Redirect(settings.Issuer
                + "/realms/commerce-admin/protocol/openid-connect/auth?client_id=admin-enrollment&response_type=code&scope=openid"
                + "&redirect_uri=" + Uri.EscapeDataString(settings.Control + "/enrolled")
                + "&code_challenge_method=S256&code_challenge=" + System.Buffers.Text.Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32))));
            _ = payment.MapGet("/enrolled", () => Microsoft.AspNetCore.Http.Results.Redirect(settings.BrowserOrigin("admin") + "/sign-in"));
        }

        return payment;
    }

    private static X509Certificate2 DevelopmentCertificate()
    {
        using var store = new X509Store(StoreName.My, StoreLocation.CurrentUser);
        store.Open(OpenFlags.ReadOnly);
        return store.Certificates.Where(c => c.HasPrivateKey && c.Extensions["1.3.6.1.4.1.311.84.1.1"] is not null
            && c.MatchesHostname("127.0.0.1") && c.Verify()).MaxBy(c => c.NotAfter)
            ?? throw new InvalidOperationException("Trust an ASP.NET Core development certificate for 127.0.0.1 with dotnet dev-certs https --trust.");
    }
}
