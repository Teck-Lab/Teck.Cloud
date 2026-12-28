using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.Json;
using Aspire.Hosting.Testing;
using Npgsql;
using Teck.Cloud.Commerce.Licensing.Host;
using Teck.Cloud.Commerce.Orders.Host;

namespace Commerce.Lifecycle;

internal static class Program
{
    private static readonly TimeSpan Cleanup = TimeSpan.FromSeconds(35);

    internal static async Task<int> Main(string[] args)
    {
        using var lifetime = new CancellationTokenSource(TimeSpan.FromMinutes(15));
        using var signal = PosixSignalRegistration.Create(PosixSignal.SIGTERM, context =>
        {
            context.Cancel = true;
            lifetime.Cancel();
        });
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            lifetime.Cancel();
        };
        try
        {
            var file = Environment.GetEnvironmentVariable("COMMERCE_E2E_DISCOVERY_FILE");
            if (string.IsNullOrEmpty(file))
            {
                return 1;
            }

            var advertised = await AdvertisedAsync(lifetime.Token).ConfigureAwait(false);
            var negative = args is ["--verify-failed-setup"];
            var directory = Path.GetDirectoryName(file)!;
            var run = new RunSettings(directory, advertised, negative);
            await RunAsync(run, file, directory, negative, lifetime.Token).ConfigureAwait(false);
            Console.WriteLine("Commerce owned stack disposed");
            return 0;
        }
        catch (Exception failure)
        {
            // Framework exception messages can contain endpoint credentials or OIDC responses.
            var reason = failure is HttpRequestException http ? http.HttpRequestError.ToString() : failure.GetType().Name;
            Console.WriteLine("Commerce failure: " + reason + " " + failure.GetBaseException().GetType().Name);
            return 1;
        }
    }

    private static async Task<string> AdvertisedAsync(CancellationToken token)
    {
        var host = Environment.GetEnvironmentVariable("TECK_REDIS_ADVERTISED_HOST");
        if (Uri.CheckHostName(host) is UriHostNameType.Dns or UriHostNameType.IPv4)
        {
            var addresses = await Dns.GetHostAddressesAsync(host!, AddressFamily.InterNetwork, token).ConfigureAwait(false);
            if (addresses.FirstOrDefault(ip => !IPAddress.IsLoopback(ip) && !ip.Equals(IPAddress.Any)) is { } address)
            {
                return address.ToString();
            }
        }

        Console.WriteLine("Commerce TECK_REDIS_ADVERTISED_HOST must resolve to a reachable IPv4 address");
        throw new InvalidOperationException("Invalid Sentinel address.");
    }

    private static async Task RunAsync(RunSettings run, string file, string directory, bool negative, CancellationToken token)
    {
        using var setup = CancellationTokenSource.CreateLinkedTokenSource(token);
        setup.CancelAfter(TimeSpan.FromMinutes(5));
        using var certificate = RunCertificates.Create(directory);
        Realms.Write(directory, run);
        using var handler = new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false };
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };
        var provider = new Provider(run, http);
        var payment = Listener(options => options.Listen(IPAddress.Loopback, 0, listen => listen.UseHttps(certificate)));
        await using var paymentLifetime = payment.ConfigureAwait(false);
        provider.Map(payment);
        await payment.StartAsync(setup.Token).ConfigureAwait(false);
        run.Payment = payment.Urls.Single();
        var stop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var control = Listener(options => options.Listen(IPAddress.Loopback, 0));
        await using var controlLifetime = control.ConfigureAwait(false);
        _ = control.MapGet("/enrolled", () => Results.Text("Enrolled"));
        _ = control.MapPost("/bind-placement", provider.BindAsync);
        var secret = "Bearer " + run.Secret("control");
        _ = control.MapPost("/shutdown", (HttpContext context) =>
        {
            if (!string.Equals(context.Request.Headers.Authorization, secret, StringComparison.Ordinal))
            {
                return Results.Unauthorized();
            }

            context.Response.OnCompleted(() =>
            {
                _ = stop.TrySetResult();
                return Task.CompletedTask;
            });
            return Results.NoContent();
        });
        await control.StartAsync(setup.Token).ConfigureAwait(false);
        run.Control = control.Urls.Single();
        Console.WriteLine("Commerce control " + run.Control);
        await StackAsync(run, file, negative, http, stop.Task, setup.Token, token).ConfigureAwait(false);
    }

    private static WebApplication Listener(Action<Microsoft.AspNetCore.Server.Kestrel.Core.KestrelServerOptions> configure)
    {
        var builder = WebApplication.CreateSlimBuilder();
        _ = builder.Logging.ClearProviders();
        _ = builder.WebHost.ConfigureKestrel(configure);
        return builder.Build();
    }

    private static async Task StackAsync(RunSettings run, string file, bool negative, HttpClient http, Task stop, CancellationToken setup, CancellationToken lifetime)
    {
        Console.WriteLine("Commerce starting Aspire");
        var builder = await DistributedApplicationTestingBuilder.CreateAsync<Projects.Commerce_AppHost>(setup).ConfigureAwait(false);
        _ = builder.Services.AddLogging(logging => logging.ClearProviders());
        run.Attach(builder);
        Console.WriteLine("Commerce starting resources");
        var app = await builder.BuildAsync(setup).ConfigureAwait(false);
        try
        {
            await app.StartAsync(setup).ConfigureAwait(false);
            Console.WriteLine("Commerce starting keycloak");
            await app.ResourceNotifications.WaitForResourceAsync("keycloak", KnownResourceStates.Running, setup).ConfigureAwait(false);
            run.Resolve((name, endpoint) => app.GetEndpoint(name, endpoint).Port);
            using var discovery = CancellationTokenSource.CreateLinkedTokenSource(setup);
            discovery.CancelAfter(TimeSpan.FromSeconds(90));
            await Readiness.DiscoveryAsync(http, run, discovery.Token).ConfigureAwait(false);
            Console.WriteLine("Commerce provisioning realms and persistence");
            await Realms.ProvisionAsync(run, setup).ConfigureAwait(false);
            await Provisioning.InitializeAsync(run, MigrateAsync, setup).ConfigureAwait(false);
            run.Configure();
            await Task.WhenAll(StartAsync(app, "orders", setup), StartAsync(app, "licensing", setup)).ConfigureAwait(false);
            await Task.WhenAll(
                Readiness.BackendAsync(http, run, "orders", negative: false, setup),
                Readiness.BackendAsync(http, run, "licensing", negative, setup)).ConfigureAwait(false);
            if (!negative)
            {
                await Task.WhenAll(StartEdgeAsync(app, run, http, "storefront", "customer-gateway", setup), StartEdgeAsync(app, run, http, "admin", "admin-gateway", setup)).ConfigureAwait(false);
                await Realms.RequirePasswordDenialAsync(run, setup).ConfigureAwait(false);
                Console.WriteLine("Commerce password only staff denied");
                await DiscoverAsync(run, file, setup).ConfigureAwait(false);
                await stop.WaitAsync(lifetime).ConfigureAwait(false);
            }
        }
        finally
        {
            using var timeout = new CancellationTokenSource(Cleanup);
            try
            {
                await app.StopAsync(timeout.Token).ConfigureAwait(false);
            }
            finally
            {
                await app.DisposeAsync().AsTask().WaitAsync(timeout.Token).ConfigureAwait(false);
            }
        }
    }

    private static async Task MigrateAsync(RunSettings run, CancellationToken token)
    {
        await OrdersHost.MigrateAsync(
            [
                "--migrate",
                "--ConnectionStrings:orders=" + run.ServiceDatabase("orders", migrate: true),
                "--CommerceOrders:MessagingSchema=" + RunSettings.OrdersMessagingSchema,
            ],
            token).ConfigureAwait(false);
        await LicensingHost.MigrateAsync(["--migrate", "--ConnectionStrings:LicensingWrite=" + run.ServiceDatabase("licensing", migrate: true)], token).ConfigureAwait(false);

        // Exercise the real Aspire roles only in the assembled test fixture.
        await VerifyDatabaseRolesAsync(run, "orders", "licensing", token).ConfigureAwait(false);
        await VerifyDatabaseRolesAsync(run, "licensing", "orders", token).ConfigureAwait(false);
    }

    private static async Task VerifyDatabaseRolesAsync(RunSettings run, string service, string other, CancellationToken token)
    {
        foreach (var migrate in new[] { false, true })
        {
            var settings = new NpgsqlConnectionStringBuilder(run.ServiceDatabase(service, migrate)) { Database = other };
            var sibling = new NpgsqlConnection(settings.ConnectionString);
            await using var lifetime = sibling.ConfigureAwait(false);
            try
            {
                await sibling.OpenAsync(token).ConfigureAwait(false);
                throw new InvalidOperationException($"A {service} login could connect to {other}.");
            }
            catch (PostgresException ex) when (string.Equals(ex.SqlState, PostgresErrorCodes.InsufficientPrivilege, StringComparison.Ordinal))
            {
                // Authentication succeeded and PostgreSQL denied CONNECT.
            }
        }

        var runtime = new NpgsqlConnection(run.ServiceDatabase(service));
        await using var runtimeLifetime = runtime.ConfigureAwait(false);
        await runtime.OpenAsync(token).ConfigureAwait(false);
        var command = runtime.CreateCommand();
        await using var commandLifetime = command.ConfigureAwait(false);
        command.CommandText = "SELECT has_database_privilege(current_database(), 'CREATE') OR " +
            "EXISTS (SELECT FROM pg_namespace WHERE has_schema_privilege(oid, 'CREATE')) OR " +
            """has_table_privilege('public."__EFMigrationsHistory"', 'INSERT,UPDATE,DELETE')""";
        if (await command.ExecuteScalarAsync(token).ConfigureAwait(false) is not false)
        {
            throw new InvalidOperationException($"The {service} runtime can modify schema or migration history.");
        }
    }

    private static async Task StartEdgeAsync(DistributedApplication app, RunSettings run, HttpClient http, string name, string gateway, CancellationToken token)
    {
        await StartAsync(app, gateway, token).ConfigureAwait(false);
        await Readiness.WebAsync(http, run.Origin(gateway, "https"), "/health/ready", token).ConfigureAwait(false);
        await StartAsync(app, name + "-migrate", token, migration: true).ConfigureAwait(false);
        await StartAsync(app, name + "-repeat", token, migration: true).ConfigureAwait(false);
        await StartAsync(app, name, token).ConfigureAwait(false);
        await Readiness.WebAsync(http, run.Origin(name), "/sign-in", token).ConfigureAwait(false);
    }

    private static async Task StartAsync(DistributedApplication app, string name, CancellationToken token, bool migration = false)
    {
        Console.WriteLine("Commerce starting " + name);
        var result = await app.ResourceCommands.ExecuteCommandAsync(name, KnownResourceCommands.StartCommand, token).ConfigureAwait(false);
        if (!result.Success)
        {
            Console.WriteLine("Commerce failure: start command " + name);
            throw new InvalidOperationException("Failed to start resource.");
        }

        if (migration)
        {
            var completed = await app.ResourceNotifications.WaitForResourceAsync(name, e => e.Snapshot.ExitCode.HasValue, token).ConfigureAwait(false);
            if (completed.Snapshot.ExitCode != 0)
            {
                Console.WriteLine("Commerce failure: " + name + " nonzero exit");
                await DiagnoseAsync(app, completed.ResourceId, token).ConfigureAwait(false);
                throw new InvalidOperationException("Migration failed.");
            }
        }
        else
        {
            await app.ResourceNotifications.WaitForResourceAsync(name, KnownResourceStates.Running, token).ConfigureAwait(false);
        }
    }

    private static async Task DiagnoseAsync(DistributedApplication app, string name, CancellationToken token)
    {
        var logs = app.Services.GetRequiredService<ResourceLoggerService>();
        var categories = new HashSet<string>(StringComparer.Ordinal);
        string[] labels = ["An explicit data scope is required", "RequiredScopeCommandInterceptor", "PendingModelChangesWarning", "NpgsqlException", "Connection refused", "authentication failed", "Unable to resolve service", "PostgresException", "InvalidOperationException", "MigrationCommandExecutor", "ApplyMigrationsAsync", "OperationContext"];
        await foreach (var lines in logs.GetAllAsync(name).WithCancellation(token).ConfigureAwait(false))
        {
            categories.UnionWith(labels.Where(label => lines.Any(row => row.Content.Contains(label, StringComparison.OrdinalIgnoreCase))));
        }

        Console.WriteLine("Commerce failure: migration " + string.Join(' ', categories));
    }

    private static async Task DiscoverAsync(RunSettings run, string file, CancellationToken token)
    {
        var data = new
        {
            storefront = run.Origin("storefront"),
            admin = run.Origin("admin"),
            keycloak = run.Keycloak,
            payment = run.Payment,
            tenants = run.Tenants,
            placements = run.Placements,
        };
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Options = FileOptions.Asynchronous };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        var stream = new FileStream(file + ".new", options);
        await using (stream.ConfigureAwait(false))
        {
            await JsonSerializer.SerializeAsync(stream, data, cancellationToken: token).ConfigureAwait(false);
        }

        File.Move(file + ".new", file);
    }
}
