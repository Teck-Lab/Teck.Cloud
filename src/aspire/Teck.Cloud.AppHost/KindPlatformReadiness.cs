using System.Diagnostics;

namespace Teck.Cloud.AppHost;

/// <summary>Checks named workloads and database admission in the owned KIND cluster.</summary>
internal static class KindPlatformReadiness
{
    internal static async Task WaitForRolloutAsync(KindHelmChartResource chart, string workload, CancellationToken cancellationToken)
    {
        string[] args = ["--kubeconfig", chart.Parent.KubeconfigPath, "--namespace", chart.Namespace!, "rollout", "status", workload, "--timeout=300s"];
        var error = await KubectlErrorAsync(args, cancellationToken).ConfigureAwait(false);
        if (error is not null)
        {
            throw new InvalidOperationException($"KIND platform {chart.Name}/{workload} did not become ready: {error}");
        }
    }

    internal static async Task WaitForDatabaseAdmissionAsync(string kubeconfig, string manifest, CancellationToken cancellationToken)
    {
        string[] args = ["--kubeconfig", kubeconfig, "-n", "identity", "apply", "--server-side", "--dry-run=server", "--request-timeout=10s", "-f", manifest];
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(1));
        while (await KubectlErrorAsync(args, deadline.Token).ConfigureAwait(false) is { } error)
        {
            if (!error.Contains("cnpg-webhook-service", StringComparison.Ordinal) ||
                (!error.Contains("connection refused", StringComparison.Ordinal) && !error.Contains("no endpoints available", StringComparison.Ordinal)))
            {
                throw new InvalidOperationException($"KIND identity database admission failed: {error}");
            }

            await Task.Delay(TimeSpan.FromSeconds(1), deadline.Token).ConfigureAwait(false);
        }
    }

    private static async Task<string?> KubectlErrorAsync(string[] arguments, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(FindKubectl())
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using var process = new Process { StartInfo = start };
        _ = process.Start();
        var output = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var error = process.StandardError.ReadToEndAsync(cancellationToken);
        try
        {
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            var stdout = await output.ConfigureAwait(false);
            var stderr = await error.ConfigureAwait(false);
            return process.ExitCode == 0 ? null : $"{stdout} {stderr}";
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

    private static string FindKubectl()
    {
        var executable = OperatingSystem.IsWindows() ? "kubectl.exe" : "kubectl";
        return (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Where(Path.IsPathFullyQualified)
            .Select(directory => Path.Combine(directory, executable))
            .FirstOrDefault(File.Exists)
            ?? throw new FileNotFoundException("KIND platform readiness requires kubectl on an absolute PATH entry.");
    }
}
