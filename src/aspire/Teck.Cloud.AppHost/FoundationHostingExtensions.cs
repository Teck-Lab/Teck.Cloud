using System.Text.Json;

namespace Teck.Cloud.AppHost;

/// <summary>Local dependency resources shared by development and application E2E.</summary>
internal static class FoundationHostingExtensions
{
    /// <summary>Adds PostgreSQL, RabbitMQ and the development identity provider.</summary>
    /// <param name="builder">The application builder.</param>
    /// <param name="identityDirectory">Optional shared identity assets directory for isolated fixture AppHosts.</param>
    /// <exception cref="InvalidOperationException">The shared identity image or build definition is missing.</exception>
    internal static void AddFoundationServices(this IDistributedApplicationBuilder builder, string? identityDirectory = null)
    {
        identityDirectory ??= Path.Combine(builder.AppHostDirectory, "Identity");
        var postgres = builder.AddPostgres("postgres").WithImage("postgres", "18.7-alpine").WithImageRegistry("dhi.io").WithImageSHA256("8bffc47fc01fbad9a7346bb6ec483363bbf1731bf21e2981e4f18630a10bac75");
        _ = postgres.AddDatabase("application-db");
        var identityDatabase = postgres.AddDatabase("keycloak-db", "keycloak");

        // RabbitMQ restricts guest to loopback. Aspire's health check connects through a mapped port.
        var brokerUser = builder.AddParameter("rabbitmq-user", "teck", publishValueAsDefault: true);
        _ = builder.AddRabbitMQ("rabbitmq", userName: brokerUser).WithManagementPlugin()
            .WithImage("rabbitmq", "4.4.2").WithImageRegistry("dhi.io").WithImageSHA256("21134c1bdef2438223405f5d88ec6ee01b8bca8691d8a0ef106768fe2bd77db5")
            .WithEnvironment("RABBITMQ_ENABLED_PLUGINS_FILE", "/var/lib/rabbitmq/enabled_plugins")
            .WithEntrypoint("sh").WithArgs("-ec", "echo '[rabbitmq_management].' > /var/lib/rabbitmq/enabled_plugins && exec rabbitmq-server");
        var customerSecret = builder.AddParameter("keycloak-customer-gateway-secret", new GenerateParameterDefault { MinLength = 48, Special = false }, secret: true);
        var readerSecret = builder.AddParameter("keycloak-tenant-reader-secret", new GenerateParameterDefault { MinLength = 48, Special = false }, secret: true);
        var adminSecret = builder.AddParameter("keycloak-admin-gateway-secret", new GenerateParameterDefault { MinLength = 48, Special = false }, secret: true);
        using var runtime = JsonDocument.Parse(File.ReadAllText(Path.Combine(identityDirectory, "runtime.json")));
        var image = runtime.RootElement.GetProperty("image").GetString() ?? throw new InvalidOperationException("The Keycloak image is required.");
        var dockerfile = runtime.RootElement.GetProperty("dockerfile").GetString() ?? throw new InvalidOperationException("The Keycloak Dockerfile is required.");
        var databaseEndpoint = postgres.GetEndpoint("tcp");
        var realm = new ContainerFile
        {
            Name = LocalIdentityRealm.FileName,
            Contents = LocalIdentityRealm.Create(identityDirectory),
        };
        var keycloak = builder.AddKeycloak("keycloak")
            .WithEnvironment("TECK_TENANT_READER_SECRET", readerSecret)
            .WithEnvironment("TECK_CUSTOMER_GATEWAY_SECRET", customerSecret)
            .WithEnvironment("TECK_ADMIN_GATEWAY_SECRET", adminSecret)
            .WithEnvironment("KC_DB", "postgres")
            .WithEnvironment("KC_DB_URL", ReferenceExpression.Create($"jdbc:postgresql://{databaseEndpoint.Property(EndpointProperty.Host)}:{databaseEndpoint.Property(EndpointProperty.Port)}/keycloak"))
            .WithEnvironment("KC_DB_USERNAME", postgres.Resource.UserNameReference)
            .WithEnvironment("KC_DB_PASSWORD", postgres.Resource.PasswordParameter)
            .WithEnvironment("KC_HTTP_ENABLED", "true")
            .WithEnvironment("KC_HOSTNAME_STRICT", "false")
            .WithContainerFiles("/usr/share/keycloak/data/import", [realm], defaultOwner: 65532, defaultGroup: 65532)
            .WithArgs("--import-realm")
            .WithDockerfile(Path.GetFullPath(Path.Combine(builder.AppHostDirectory, "..", "..", "..")), dockerfile)
            .WaitFor(identityDatabase);
        _ = keycloak.WithAnnotation(new ContainerImageAnnotation { Image = image }, ResourceAnnotationMutationBehavior.Replace);
        if (runtime.RootElement.GetProperty("optimized").GetBoolean())
        {
            _ = keycloak.WithArgs(context =>
            {
                context.Args.Clear();
                context.Args.Add("start");
                context.Args.Add("--optimized");
                context.Args.Add("--import-realm");
            });
        }
    }
}
