using System.Text.Json;

namespace Teck.Cloud.AppHost.Commerce;

internal static class CommerceInfrastructure
{
    internal static void AddDependencies(IDistributedApplicationBuilder builder, string directory, string? previewImageId = null)
    {
        using var runtime = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Identity", "runtime.json")));
        var image = runtime.RootElement.GetProperty("image").GetString()!.Split(':');
        if (previewImageId is not null)
        {
            image[1] += "-preview-" + previewImageId;
        }

        var postgres = builder.AddContainer("database", "dhi.io/postgres", "18.7-alpine").WithImageSHA256("8bffc47fc01fbad9a7346bb6ec483363bbf1731bf21e2981e4f18630a10bac75")
            .WithEnvironment("POSTGRES_DB", "keycloak").WithEndpoint(targetPort: 5432, name: "tcp", isProxied: false);
        _ = builder.AddContainer("keycloak", image[0], image[1])
            .WithImagePullPolicy(ImagePullPolicy.Never)
            .WithHttpsEndpoint(targetPort: 8443, name: "https", isProxied: false)
            .WithContainerFiles("/usr/share/keycloak/data/import", Path.Combine(directory, "realms"), 65532, 65532)
            .WithContainerFiles("/usr/share/keycloak/tls", Path.Combine(directory, "keycloak"), 65532, 65532)
            .WithEnvironment("KC_HTTP_ENABLED", "false")
            .WithEnvironment("KC_HTTPS_CERTIFICATE_FILE", "/usr/share/keycloak/tls/server.crt")
            .WithEnvironment("KC_HTTPS_CERTIFICATE_KEY_FILE", "/usr/share/keycloak/tls/server.key")
            .WithEnvironment("KC_HOSTNAME_STRICT", "false")
            .WithEnvironment("KC_BOOTSTRAP_ADMIN_USERNAME", "admin")
            .WithEnvironment("KC_DB", "postgres").WithEnvironment("KC_DB_USERNAME", "postgres")
            .WithEnvironment("KC_DB_URL", "jdbc:postgresql://database:5432/keycloak")
            .WithArgs("start", "--optimized", "--import-realm").WaitFor(postgres);
        _ = builder.AddContainer("rabbitmq", "dhi.io/rabbitmq", "4.4.2").WithImageSHA256("21134c1bdef2438223405f5d88ec6ee01b8bca8691d8a0ef106768fe2bd77db5")
            .WithEnvironment("RABBITMQ_DEFAULT_USER", "commerce").WithEndpoint(targetPort: 5672, name: "tcp", isProxied: false);
        foreach (var name in new[] { "shared", "dedicated", "standby" })
        {
            _ = builder.AddContainer(name, "dhi.io/postgres", "18.7-alpine").WithImageSHA256("8bffc47fc01fbad9a7346bb6ec483363bbf1731bf21e2981e4f18630a10bac75")
                .WithEndpoint(targetPort: 5432, name: "tcp", isProxied: false)
                .WithContainerFiles("/opt/placement", Path.Combine(directory, "postgres"))
                .WithEnvironment("TARGET", name).WithEnvironment("POSTGRES_DB", "placement")
                .WithEntrypoint("sh").WithArgs("-ec", File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "placement.sh")));
        }
    }
}
