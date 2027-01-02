using System.Text.Json;

namespace Teck.Cloud.AppHost.Commerce;

/// <summary>Browser origins for a single isolated worker preview.</summary>
internal sealed class Preview
{
    private readonly string _directory;

    private Preview(string id, string directory)
    {
        Id = id;
        _directory = directory;
    }

    internal string Id { get; }

    internal string ImageId => Environment.GetEnvironmentVariable("TECK_PREVIEW_IMAGE") is { } image
        ? ForId(image, _directory).Id
        : Id;

    internal string Identity => Origin("auth");

    internal static Preview? FromEnvironment()
    {
        var path = Environment.GetEnvironmentVariable("TECK_PREVIEW_RUN");
        return string.IsNullOrEmpty(path) ? null : ForId(Environment.GetEnvironmentVariable("TECK_PREVIEW_ID"), path);
    }

    internal static Preview ForId(string? id, string path) =>
        !Path.IsPathFullyQualified(path) || id is null || id.Length != 16 || !id.All(char.IsAsciiHexDigitLower)
            ? throw new InvalidOperationException("Invalid preview run ID.")
            : new Preview(id, path);

    internal string Origin(string name)
    {
        var host = name switch
        {
            "storefront" => "store",
            "customer-gateway" => "api",
            "admin-gateway" => "admin-api",
            _ => name,
        };
        return "https://" + host + "-" + Id + ".dev.tecklab.dk";
    }

    internal void Register(RunSettings settings, string certificates)
    {
        // Only loopback web listeners are published. Never serialize the service environment.
        var routes = new
        {
            certificates,
            store = settings.Origin("storefront"),
            admin = settings.Origin("admin"),
            customer = settings.Origin("customer-gateway", "https"),
            staff = settings.Origin("admin-gateway", "https"),
            auth = settings.Keycloak,
            payment = settings.Payment,
        };
        Write("routes", JsonSerializer.Serialize(routes));
    }

    internal void Ready() => Write("ready", "ready");

    private void Write(string name, string content)
    {
        var path = Path.Combine(_directory, name);
        File.WriteAllText(path + ".tmp", content);
        File.Move(path + ".tmp", path);
    }
}
