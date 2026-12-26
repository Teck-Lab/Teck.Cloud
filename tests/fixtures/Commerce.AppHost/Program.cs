using System.Globalization;
using System.Reflection;
using Teck.Cloud.AppHost.Commerce;

namespace Commerce.AppHost;

/// <summary>Ephemeral commerce network. The lifecycle driver supplies per-resource secrets and start fences.</summary>
public static class Program
{
    /// <summary>Builds the browser fixture.</summary>
    /// <param name="args">Aspire settings.</param>
    /// <returns>The owned stack lifetime.</returns>
    /// <exception cref="InvalidOperationException">The private run directory was not supplied.</exception>
    public static async Task Main(string[] args)
    {
        var builder = DistributedApplication.CreateBuilder(args);
        var root = Path.GetFullPath(Path.Combine(builder.AppHostDirectory, "..", "..", ".."));
        var directory = Path.GetDirectoryName(Environment.GetEnvironmentVariable("COMMERCE_E2E_DISCOVERY_FILE"))
            ?? throw new InvalidOperationException("Launch through the Commerce.E2ETests driver.");

        // Build through project references before the driver switches to its private home and test CA.
        var configuration = typeof(Program).Assembly.GetCustomAttribute<AssemblyConfigurationAttribute>()!.Configuration;
        IResourceBuilder<ExecutableResource> AddService(string name, string projectDirectory)
        {
            var cwd = Path.Combine(root, "src", "services", projectDirectory);
            return builder.AddExecutable(name, "dotnet", cwd, "run", "--no-build", "--no-launch-profile", "--configuration", configuration);
        }

        CommerceInfrastructure.AddDependencies(builder, directory);
        AddRedis(builder);
        _ = AddService("orders", "commerce/orders/Orders.Host")
            .WithHttpEndpoint(name: "http", isProxied: false)
            .WithHttpEndpoint(name: "grpc", isProxied: false).WithExplicitStart();
        _ = AddService("licensing", "commerce/licensing/Licensing.Host")
            .WithHttpEndpoint(name: "grpc", isProxied: false).WithExplicitStart();
        _ = AddService("customer-gateway", "gateway/customer-gateway/CustomerGateway.Host")
            .WithHttpsEndpoint(name: "https", isProxied: false).WithExplicitStart();
        _ = AddService("admin-gateway", "gateway/admin-gateway/AdminGateway.Host")
            .WithHttpsEndpoint(name: "https", isProxied: false).WithExplicitStart();
        foreach (var name in new[] { "storefront", "admin" })
        {
            var cwd = Path.Combine(root, "src", "apps", name);
            _ = builder.AddExecutable(name, "bun", cwd, "run", "start", "--hostname", "127.0.0.1")
                .WithHttpEndpoint(name: "http", env: "PORT", isProxied: false).WithExplicitStart();
            _ = builder.AddExecutable(name + "-migrate", "bun", cwd, "run", "db:migrate:auth").WithExplicitStart();
            _ = builder.AddExecutable(name + "-repeat", "bun", cwd, "run", "db:migrate:auth").WithExplicitStart();
        }

        var app = builder.Build();
        await using var lifetime = app.ConfigureAwait(false);
        await app.RunAsync().ConfigureAwait(false);
    }

    private static void AddRedis(IDistributedApplicationBuilder builder)
    {
        var script = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "redis.sh"));
        var primary = Node("redis-primary", "primary", 6379);
        var port = primary.GetEndpoint("tcp", KnownNetworkIdentifiers.LocalhostNetwork).Property(EndpointProperty.Port);
        _ = Node("redis-replica", "replica", 6379).WithEnvironment("REDIS_PRIMARY_PORT", port).WaitFor(primary);
        for (var index = 1; index <= 3; index++)
        {
            _ = Node("sentinel-" + index.ToString(CultureInfo.InvariantCulture), "sentinel", 26379)
                .WithEnvironment("REDIS_PRIMARY_PORT", port).WaitFor(primary);
        }

        IResourceBuilder<ContainerResource> Node(string name, string role, int targetPort)
        {
            var node = builder.AddContainer(name, "dhi.io/redis", "8.12.2-debian13-compat").WithImageSHA256("c201e4e5f0c92fe9e092ab74941f8b483cccece7a9a9a9f4d913d950dd8275c5")
                .WithEndpoint(targetPort: targetPort, name: "tcp", isProxied: false)
                .WithEndpoint("tcp", endpoint => endpoint.TargetHost = "0.0.0.0")
                .WithEnvironment("REDIS_ROLE", role).WithEntrypoint("sh").WithArgs("-ec", script);
            return node.WithEnvironment("REDIS_ADVERTISED_PORT", node.GetEndpoint("tcp", KnownNetworkIdentifiers.LocalhostNetwork).Property(EndpointProperty.Port));
        }
    }
}
