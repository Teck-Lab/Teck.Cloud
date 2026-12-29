namespace Teck.Cloud.AppHost.Commerce;

/// <summary>Reconcile a single explicitly started UI and gateway until the AppHost stops.</summary>
internal static class EdgeLifetime
{
    internal static async Task RunAsync(string directory, string name, string origin, Func<bool, CancellationToken, Task> start, Func<CancellationToken, Task> stop, CancellationToken lifetime)
    {
        var request = Path.Combine(directory, name + ".want");
        var ready = Path.Combine(directory, name + ".ready");
        var failed = Path.Combine(directory, name + ".failed");
        var migrate = true;
        while (!lifetime.IsCancellationRequested)
        {
            if (File.Exists(request))
            {
                using var startup = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
                startup.CancelAfter(TimeSpan.FromMinutes(10));
                try
                {
                    await start(migrate, startup.Token).ConfigureAwait(false);
                    migrate = false;
                    await File.WriteAllTextAsync(ready + ".tmp", origin, lifetime).ConfigureAwait(false);
                    File.Move(ready + ".tmp", ready);
                }
                catch (Exception ex) when (!lifetime.IsCancellationRequested)
                {
                    await Console.Error.WriteLineAsync(("Unable to start " + name + " (" + ex.GetType().Name + ")").AsMemory(), lifetime).ConfigureAwait(false);
                    await File.WriteAllTextAsync(failed, "failed", lifetime).ConfigureAwait(false);
                }

                while (File.Exists(request))
                {
                    await Task.Delay(250, lifetime).ConfigureAwait(false);
                }

                File.Delete(ready);
                using var shutdown = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
                shutdown.CancelAfter(TimeSpan.FromSeconds(45));
                try
                {
                    await stop(shutdown.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (!lifetime.IsCancellationRequested)
                {
                    await Console.Error.WriteLineAsync(("Unable to stop " + name + " (" + ex.GetType().Name + ")").AsMemory(), lifetime).ConfigureAwait(false);
                    await File.WriteAllTextAsync(failed, "failed", lifetime).ConfigureAwait(false);
                    return;
                }

                File.Delete(failed);
            }

            await Task.Delay(250, lifetime).ConfigureAwait(false);
        }
    }
}
