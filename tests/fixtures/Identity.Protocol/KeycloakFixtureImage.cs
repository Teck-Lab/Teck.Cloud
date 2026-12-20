using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using DotNet.Testcontainers.Configurations;

namespace Identity.Protocol;

internal sealed class KeycloakFixtureImage(string reference, string? id = null, string? fingerprint = null)
{
    private const string Descriptor = "Identity/runtime.json";
    private const string SourceDescriptor = "src/aspire/Teck.Cloud.AppHost/Identity/runtime.json";
    private const string Builder = "src/apps/keycloak-theme/image/build.mjs";
    private static readonly Lazy<KeycloakFixtureImage> Local = new(Prepare);

    internal string Reference { get; } = reference;

    internal bool IsLocal => id is not null;

    internal static KeycloakFixtureImage Resolve(JsonElement descriptor, string? imageOverride = null)
    {
        return imageOverride is not null || string.Equals(Environment.GetEnvironmentVariable("GITHUB_ACTIONS"), "true", StringComparison.Ordinal)
            ? new KeycloakFixtureImage(imageOverride ?? descriptor.GetProperty("image").GetString()
                ?? throw new InvalidOperationException("The Keycloak fixture image is missing."))
            : Local.Value;
    }

    internal async Task VerifyContainerAsync(string containerId, CancellationToken cancellationToken)
    {
        if (!IsLocal)
        {
            return;
        }

        using var docker = TestcontainersSettings.OS.DockerEndpointAuthConfig.GetDockerClientBuilder(Guid.Empty)
            .WithTimeout(TimeSpan.FromSeconds(15)).Build();
        var container = await docker.Containers.InspectContainerAsync(containerId, cancellationToken).ConfigureAwait(false);
        if (!string.Equals(container.Config?.Image, Reference, StringComparison.Ordinal)
            || container.Image is not { } actualId
            || !string.Equals(NormalizeId(actualId), id, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Keycloak fixture {containerId} did not start with the verified image {Reference} ({id}).");
        }

        Console.WriteLine($"Keycloak fixture {containerId}: {Reference} {id} source={fingerprint}");
    }

    private static string NormalizeId(string value) => value.StartsWith("sha256:", StringComparison.Ordinal) ? value : $"sha256:{value}";

    private static KeycloakFixtureImage Prepare()
    {
        var assemblyDirectory = Path.GetDirectoryName(typeof(KeycloakFixtureImage).Assembly.Location)
            ?? throw new InvalidOperationException("Cannot locate the Keycloak test assembly checkout.");
        for (var directory = new DirectoryInfo(assemblyDirectory); directory is not null; directory = directory.Parent)
        {
            var builder = Path.Combine(directory.FullName, Builder);
            var descriptor = Path.Combine(directory.FullName, SourceDescriptor);
            if (!File.Exists(builder) || !File.Exists(descriptor))
            {
                continue;
            }

            var copied = Path.Combine(assemblyDirectory, Descriptor);
            return File.ReadAllBytes(copied).AsSpan().SequenceEqual(File.ReadAllBytes(descriptor))
                ? Prepare(directory.FullName, builder)
                : throw new InvalidOperationException("The copied Keycloak descriptor does not match the test assembly's checkout.");
        }

        throw new InvalidOperationException("Cannot locate the Keycloak image builder in the test assembly's checkout.");
    }

    private static KeycloakFixtureImage Prepare(string root, string builder)
    {
        var endpoint = TestcontainersSettings.OS.DockerEndpointAuthConfig.Endpoint;
        var startInfo = new ProcessStartInfo("node")
        {
            WorkingDirectory = root,
            UseShellExecute = false,
            RedirectStandardOutput = true,
        };
        startInfo.ArgumentList.Add(builder);
        startInfo.ArgumentList.Add("--ensure-fixture");
        startInfo.ArgumentList.Add(endpoint.OriginalString);
        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("Could not start the Keycloak image builder.");

        // Ensure mode reserves stdout for a single small JSON result; build progress goes to stderr.
        if (!process.WaitForExit(TimeSpan.FromMinutes(10)))
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException("Keycloak fixture image preparation timed out.");
        }

        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"Keycloak fixture image preparation exited with {process.ExitCode.ToString(CultureInfo.InvariantCulture)}.");
        }

        using var result = JsonDocument.Parse(process.StandardOutput.ReadToEnd());
        var image = result.RootElement.GetProperty("image").GetString();
        var imageId = result.RootElement.GetProperty("id").GetString();
        var source = result.RootElement.GetProperty("fingerprint").GetString();
        return !string.IsNullOrEmpty(image) && !string.IsNullOrEmpty(imageId) && !string.IsNullOrEmpty(source)
            ? new KeycloakFixtureImage(image, imageId, source)
            : throw new InvalidOperationException("The Keycloak fixture builder did not return a verified image.");
    }
}
