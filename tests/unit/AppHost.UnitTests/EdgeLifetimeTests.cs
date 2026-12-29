using Shouldly;
using Teck.Cloud.AppHost.Commerce;
using Xunit;

namespace AppHost.UnitTests;

/// <summary>Exercise the request files shared with the foreground Multica environments.</summary>
public sealed class EdgeLifetimeTests
{
    /// <summary>Only requested pairs start and their migrations run once per backend.</summary>
    /// <returns>The running test.</returns>
    [Fact]
    public async Task RestartAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var directory = Directory.CreateTempSubdirectory();
        var request = Path.Combine(directory.FullName, "admin.want");
        var ready = Path.Combine(directory.FullName, "admin.ready");
        var starts = new System.Collections.Concurrent.ConcurrentQueue<bool>();
        var task = EdgeLifetime.RunAsync(
            directory.FullName,
            "admin",
            "https://example.org",
            (migrate, _) =>
            {
                starts.Enqueue(migrate);
                return Task.CompletedTask;
            },
            _ => Task.CompletedTask,
            timeout.Token);
        try
        {
            starts.ShouldBeEmpty();
            for (var i = 0; i < 2; i++)
            {
                await File.WriteAllTextAsync(request, "requested", timeout.Token).ConfigureAwait(true);
                while (!File.Exists(ready))
                {
                    await Task.Delay(50, timeout.Token).ConfigureAwait(true);
                }

                (await File.ReadAllTextAsync(ready, timeout.Token).ConfigureAwait(true)).ShouldBe("https://example.org");
                File.Delete(request);
                while (File.Exists(ready))
                {
                    await Task.Delay(50, timeout.Token).ConfigureAwait(true);
                }
            }

            starts.ToArray().ShouldBe([true, false]);
        }
        finally
        {
            await timeout.CancelAsync().ConfigureAwait(true);
            try
            {
                await task.ConfigureAwait(true);
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested)
            {
                // AppHost shutdown cancels the reconciler.
            }

            directory.Delete(recursive: true);
        }
    }
}
