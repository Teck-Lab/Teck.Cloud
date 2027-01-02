using System.ComponentModel;
using System.Diagnostics;

namespace Teck.Cloud.AppHost;

/// <summary>Runs noninteractive prerequisite probes without echoing runtime configuration.</summary>
internal static class PreflightCommand
{
    internal static string Find(string tool)
    {
        var executable = OperatingSystem.IsWindows() ? tool + ".exe" : tool;
        return (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Where(Path.IsPathFullyQualified)
            .Select(directory => Path.Combine(directory, executable))
            .FirstOrDefault(File.Exists)
            ?? throw new FileNotFoundException(tool + " is required on an absolute PATH entry.");
    }

    internal static Task<string> RunAsync(string executable, string[] arguments, string guidance, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(executable);
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        return RunAsync(start, guidance, 20, cancellationToken);
    }

    internal static async Task<string> RunAsync(ProcessStartInfo start, string guidance, int timeoutSeconds, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        start.UseShellExecute = false;
        start.RedirectStandardOutput = true;
        start.RedirectStandardError = true;
        start.RedirectStandardInput = true;
        start.CreateNoWindow = true;
        using var process = new Process { StartInfo = start };
        try
        {
            _ = process.Start();
        }
        catch (Win32Exception exception)
        {
            throw new InvalidOperationException(guidance + " The required executable could not be started.", exception);
        }

        process.StandardInput.Close();
        var output = process.StandardOutput.ReadToEndAsync(deadline.Token);
        var error = process.StandardError.ReadToEndAsync(deadline.Token);
        try
        {
            await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
            var stdout = await output.ConfigureAwait(false);
            _ = await error.ConfigureAwait(false);
            return process.ExitCode == 0
                ? stdout.Trim()
                : throw new InvalidOperationException(guidance + " The prerequisite probe failed; its output is withheld because runtime configuration can contain credentials.");
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException(guidance + " The prerequisite probe timed out.", exception);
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
}
