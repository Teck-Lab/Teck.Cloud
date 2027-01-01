using System.Text.Json;

namespace Teck.Cloud.AppHost.Commerce;

/// <summary>Browser origins for a single isolated worker preview.</summary>
internal sealed class Preview
{
    private readonly string _suffix;
    private readonly string _directory;

    private Preview(string suffix, string directory)
    {
        Slot = suffix;
        _suffix = suffix + (suffix.Length == 16 ? ".dev.tecklab.dk" : ".tecklab.dk");
        _directory = directory;
    }

    internal string Slot { get; }

    internal bool IsManagedWarp => Slot.Length == 16;

    internal string ImageTag => Environment.GetEnvironmentVariable("TECK_PREVIEW_IMAGE") is { } tag
        ? ForSlot(tag, _directory).Slot
        : Slot;

    internal string Identity => Origin("auth");

    internal static Preview? FromEnvironment()
    {
        var path = Environment.GetEnvironmentVariable("TECK_PREVIEW_RUN");
        return string.IsNullOrEmpty(path) ? null : ForSlot(Environment.GetEnvironmentVariable("TECK_PREVIEW_SLOT"), path);
    }

    internal static Preview ForSlot(string? slot, string path) =>
        !Path.IsPathFullyQualified(path) || slot is null ||
        (slot is not ("1" or "2") && (slot.Length != 16 || !slot.All(char.IsAsciiHexDigitLower)))
            ? throw new InvalidOperationException("Invalid preview reservation.")
            : new Preview(slot, path);

    internal string Origin(string name)
    {
        var host = name switch
        {
            "storefront" => "store",
            "customer-gateway" => "api",
            "admin-gateway" => "admin-api",
            _ => name,
        };
        return "https://" + host + "-" + _suffix;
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
