using System.Buffers;
using System.ComponentModel;
using System.Diagnostics;

namespace Teck.Cloud.AppHost;

internal sealed record KeycloakImageProof(string ExpectedImageId, string ProofDirectory)
{
    private static readonly SearchValues<char> LowercaseHex = SearchValues.Create("0123456789abcdef");

    internal static KeycloakImageProof? ReadEnvironment()
    {
        var marker = Environment.GetEnvironmentVariable("TECK_CI_KEYCLOAK_PREBUILT");
        var imageId = Environment.GetEnvironmentVariable("TECK_CI_KEYCLOAK_IMAGE_ID");
        var directory = Environment.GetEnvironmentVariable("TECK_CI_KEYCLOAK_PROOF_DIR");
        if (marker is null && imageId is null && directory is null)
        {
            return null;
        }

        var runtime = Environment.GetEnvironmentVariable("ASPIRE_CONTAINER_RUNTIME");
        return string.Equals(marker, "1", StringComparison.Ordinal) && imageId is not null && IsImageId(imageId) &&
            directory is not null && Path.IsPathFullyQualified(directory) && !directory.AsSpan().ContainsAny('\r', '\n') && Directory.Exists(directory) &&
            (runtime is null || string.Equals(runtime, "docker", StringComparison.Ordinal))
            ? new KeycloakImageProof(imageId, directory)
            : throw new InvalidOperationException("Prebuilt Keycloak requires complete image proof settings and Docker.");
    }

    internal async Task<KeycloakImageObservation> InspectRunningContainerAsync(string engineContainer, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(engineContainer) || !char.IsAsciiLetterOrDigit(engineContainer[0]))
        {
            throw new InvalidOperationException("Missing or invalid Keycloak container locator.");
        }

        var response = await InspectAsync(engineContainer, cancellationToken).ConfigureAwait(false);
        var fields = response.Split(' ');
        if (fields is not [var containerId, var imageId, "true\n"] ||
            (IsHash(engineContainer) && !string.Equals(engineContainer, containerId, StringComparison.Ordinal)))
        {
            throw new InvalidOperationException("Docker did not identify the running Keycloak container.");
        }

        var observed = new KeycloakImageObservation(containerId, imageId);
        Validate(observed);
        Console.WriteLine($"Keycloak container ID: {containerId}, expected image ID: {ExpectedImageId}, actual image ID: {imageId}");
        return observed;
    }

    internal void Complete(string consumerKey, KeycloakImageObservation observed)
    {
        if (consumerKey is not ("static-dynamic" or "static-static" or "aspire-identity" or "aspire-foundation"))
        {
            throw new InvalidOperationException("Unknown Keycloak proof consumer.");
        }

        Validate(observed);
        var path = Path.Combine(ProofDirectory, $"completed-{consumerKey}.txt");
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        using var writer = new StreamWriter(stream);
        writer.Write($"{observed.ContainerId} {observed.ImageId}\n");
    }

    private static bool IsHash(ReadOnlySpan<char> value) => value.Length == 64 && !value.ContainsAnyExcept(LowercaseHex);

    private static bool IsImageId(string value) => value.StartsWith("sha256:", StringComparison.Ordinal) && IsHash(value.AsSpan(7));

    private static async Task<string> InspectAsync(string engineContainer, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        var start = new ProcessStartInfo("/usr/bin/docker")
        {
            ArgumentList = { "container", "inspect", "--format", "{{.Id}} {{.Image}} {{.State.Running}}", engineContainer },
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        using var process = new Process { StartInfo = start };
        try
        {
            _ = process.Start();
        }
        catch (Win32Exception exception)
        {
            throw new InvalidOperationException("Cannot start Docker to inspect Keycloak.", exception);
        }

        var output = process.StandardOutput.ReadToEndAsync(deadline.Token);
        var error = process.StandardError.ReadToEndAsync(deadline.Token);
        try
        {
            await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
            var response = await output.ConfigureAwait(false);
            _ = await error.ConfigureAwait(false);
            return process.ExitCode == 0 ? response : throw new InvalidOperationException("Docker could not inspect the Keycloak container.");
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new InvalidOperationException("Docker Keycloak inspection exceeded 10 seconds.", exception);
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    private void Validate(KeycloakImageObservation observed)
    {
        if (!IsHash(observed.ContainerId) || !IsImageId(observed.ImageId) || !IsImageId(ExpectedImageId))
        {
            throw new InvalidOperationException("Malformed Keycloak container or image ID.");
        }

        if (!string.Equals(observed.ImageId, ExpectedImageId, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Keycloak expected image ID: {ExpectedImageId}, actual image ID: {observed.ImageId}.");
        }
    }

    internal readonly record struct KeycloakImageObservation(string ContainerId, string ImageId);
}
