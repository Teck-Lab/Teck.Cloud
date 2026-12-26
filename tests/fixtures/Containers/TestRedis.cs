using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using Testcontainers.Redis;

namespace Integration.Containers;

/// <summary>Standalone Redis reachable through the mapped port with a per-container password.</summary>
internal sealed class TestRedis : IAsyncDisposable
{
    private readonly string _password = RandomNumberGenerator.GetHexString(48);

    internal TestRedis(int databaseCount = 16)
    {
        // DHI binds only to loopback by default. Keep protected mode and authenticate redis-cli's readiness check too.
        const string configPath = "/data/integration.conf";
        var config = Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture, $"include /etc/redis/redis.conf\nbind 0.0.0.0\nrequirepass {_password}\ndatabases {databaseCount}\n"));
        Container = new RedisBuilder("dhi.io/redis:8.12.2-debian13-compat@sha256:c201e4e5f0c92fe9e092ab74941f8b483cccece7a9a9a9f4d913d950dd8275c5")
            .WithResourceMapping(config, FilePath.Of(configPath), uid: 65532, gid: 65532, fileMode: UnixFileModes.UserRead)
            .WithEnvironment("REDISCLI_AUTH", _password)
            .WithCommand("redis-server", configPath)
            .Build();
    }

    internal RedisContainer Container { get; }

    /// <inheritdoc/>
    public ValueTask DisposeAsync() => Container.DisposeAsync();

    internal Task StartAsync(CancellationToken cancellationToken) => Container.StartAsync(cancellationToken);

    internal string GetConnectionString() => Container.GetConnectionString() + ",password=" + _password;
}
