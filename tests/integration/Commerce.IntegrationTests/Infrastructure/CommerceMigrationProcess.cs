using System.Diagnostics;
using Npgsql;
using Shouldly;
using Teck.Cloud.Commerce.Licensing.Host;
using Teck.Cloud.Commerce.Orders.Host;

namespace Commerce.IntegrationTests.Infrastructure;

internal sealed class CommerceMigrationProcess : IDisposable
{
    private readonly Process _process;

    internal CommerceMigrationProcess(string connection, string readConnection, bool orders, string? schema, string application, Action<ProcessStartInfo>? configure)
    {
        var info = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
        };
        info.ArgumentList.Add((orders ? typeof(OrdersHost) : typeof(LicensingHost)).Assembly.Location);
        info.ArgumentList.Add("--migrate");
        _ = info.Environment.Remove("CommerceOrders__MessagingSchema");
        if (schema is not null)
        {
            info.ArgumentList.Add("--CommerceOrders:MessagingSchema=" + schema);
        }

        info.Environment[orders ? "ConnectionStrings__orders" : "ConnectionStrings__LicensingWrite"] =
            new NpgsqlConnectionStringBuilder(connection) { ApplicationName = application }.ConnectionString;
        info.Environment[orders ? "ConnectionStrings__orders-read" : "ConnectionStrings__LicensingRead"] = readConnection;
        configure?.Invoke(info);
        _process = Process.Start(info) ?? throw new InvalidOperationException("Could not launch migration host.");
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (!_process.HasExited)
        {
            _process.Kill(entireProcessTree: true);
        }

        _process.Dispose();
    }

    internal async Task ExpectExitAsync(string? rejection, CancellationToken cancellationToken)
    {
        var output = _process.StandardOutput.ReadToEndAsync(cancellationToken);
        var error = _process.StandardError.ReadToEndAsync(cancellationToken);
        await _process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        var errors = await error.ConfigureAwait(false);
        var log = await output.ConfigureAwait(false);
        if (rejection is null)
        {
            _process.ExitCode.ShouldBe(0, errors);
        }
        else
        {
            _process.ExitCode.ShouldNotBe(0);

            // Wolverine reports the original PostgreSQL error through its console logger.
            (errors + log).ShouldContain(rejection);
        }
    }
}
