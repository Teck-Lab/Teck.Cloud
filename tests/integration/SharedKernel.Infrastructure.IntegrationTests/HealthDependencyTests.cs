using DotNet.Testcontainers.Containers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Npgsql;
using SharedKernel.Core.MultiTenancy;
using Shouldly;
using Testcontainers.PostgreSql;
using Testcontainers.RabbitMq;
using Testcontainers.Redis;
using Xunit;

namespace SharedKernel.Infrastructure.IntegrationTests;

/// <summary>Verifies mandatory checks using real service dependencies and Wolverine listeners.</summary>
[Collection(TelemetryGroup.Name)]
public sealed class HealthDependencyTests
{
    /// <summary>Dependency outages fail readiness, recover and never fail process liveness.</summary>
    /// <returns>The verification task.</returns>
    [Fact]
    public async Task DependenciesFailAndRecoverWithoutAHostRestart()
    {
        var cancellation = TestContext.Current.CancellationToken;
        await using var database = new PostgreSqlBuilder("dhi.io/postgres:18.7-alpine@sha256:8bffc47fc01fbad9a7346bb6ec483363bbf1731bf21e2981e4f18630a10bac75").Build();
        await using var rabbit = new RabbitMqBuilder("dhi.io/rabbitmq:4.4.2@sha256:21134c1bdef2438223405f5d88ec6ee01b8bca8691d8a0ef106768fe2bd77db5").Build();
        await using var redis = new RedisBuilder("dhi.io/redis:8.12.2-debian13-compat@sha256:c201e4e5f0c92fe9e092ab74941f8b483cccece7a9a9a9f4d913d950dd8275c5").Build();
        await Task.WhenAll(database.StartAsync(cancellation), rabbit.StartAsync(cancellation), redis.StartAsync(cancellation)).ConfigureAwait(true);

        // A paused server cannot acknowledge cancellation. Bound the driver's waits in this fixture.
        var postgres = new NpgsqlConnectionStringBuilder(database.GetConnectionString()) { Timeout = 5, CommandTimeout = 5 };
        using var host = MessagingTests.BuildHost(postgres.ConnectionString, rabbit.GetConnectionString(), redis.GetConnectionString(), builder => KeycloakHealthTests.Configure(builder, new KeycloakHealthTests.DiscoveryState()));
        await using (var scope = host.Services.CreateAsyncScope())
        {
            scope.ServiceProvider.GetRequiredService<OperationContext>().Initialize(DataScope.Global);
            _ = await scope.ServiceProvider.GetRequiredService<MessageDbContext>().Database.EnsureCreatedAsync(cancellation).ConfigureAwait(true);
        }

        var checks = host.Services.GetRequiredService<HealthCheckService>();
        (await checks.CheckHealthAsync(registration => registration.Tags.Contains("startup"), cancellation).ConfigureAwait(true)).Status.ShouldBe(HealthStatus.Unhealthy);
        await host.StartAsync(cancellation).ConfigureAwait(true);
        try
        {
            var ready = await checks.CheckHealthAsync(registration => registration.Tags.Contains("ready"), cancellation).ConfigureAwait(true);
            foreach (var entry in ready.Entries)
            {
                (entry.Value.Status == HealthStatus.Healthy).ShouldBeTrue(entry.Key + ": " + entry.Value.Description);
            }

            ready.Entries.Keys.ShouldContain("postgres-messaging", StringComparer.Ordinal);
            foreach (var (container, name) in new (IContainer Container, string Name)[] { (redis, "redis"), (rabbit, "rabbitmq"), (database, "postgres-messaging") })
            {
                // Pause to simulate an outage while preserving Docker's random host port.
                await container.PauseAsync(cancellation).ConfigureAwait(true);
                try
                {
                    var offline = await checks.CheckHealthAsync(registration => string.Equals(registration.Name, name, StringComparison.Ordinal), cancellation).ConfigureAwait(true);
                    offline.Status.ShouldBe(HealthStatus.Unhealthy);
                    (await checks.CheckHealthAsync(registration => registration.Tags.Contains("live"), cancellation).ConfigureAwait(true)).Status.ShouldBe(HealthStatus.Healthy);
                }
                finally
                {
                    using var recovery = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                    await container.UnpauseAsync(recovery.Token).ConfigureAwait(true);
                }

                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                deadline.CancelAfter(TimeSpan.FromSeconds(45));
                while ((await checks.CheckHealthAsync(registration => string.Equals(registration.Name, name, StringComparison.Ordinal), deadline.Token).ConfigureAwait(true)).Status != HealthStatus.Healthy)
                {
                    await Task.Delay(250, deadline.Token).ConfigureAwait(true);
                }
            }

            (await checks.CheckHealthAsync(registration => registration.Tags.Contains("ready"), cancellation).ConfigureAwait(true)).Status.ShouldBe(HealthStatus.Healthy);
        }
        finally
        {
            await host.StopAsync(cancellation).ConfigureAwait(true);
        }

        (await checks.CheckHealthAsync(registration => string.Equals(registration.Name, "application", StringComparison.Ordinal) || registration.Tags.Contains("startup"), cancellation).ConfigureAwait(true)).Status.ShouldBe(HealthStatus.Unhealthy);
    }
}
