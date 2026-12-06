using System.Text.Json.Serialization;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.DependencyInjection;
using SharedKernel.Core.Domain;
using SharedKernel.Core.MultiTenancy;
using SharedKernel.Persistence.Caching;
using Shouldly;
using Testcontainers.Redis;
using Xunit;
using ZiggyCreatures.Caching.Fusion;
using ZiggyCreatures.Caching.Fusion.Backplane;

namespace SharedKernel.Persistence.IntegrationTests;

/// <summary>Exercises Redis-backed cache namespaces, value isolation and cross-client invalidation.</summary>
public sealed partial class CacheTests
{
    /// <summary>Global and tenant keys never collide and cached objects are detached copies.</summary>
    /// <returns>The verification task.</returns>
    [Fact]
    public async Task NamespacesAndCopiesAreIsolated()
    {
        var cancellation = TestContext.Current.CancellationToken;
        var services = new ServiceCollection();
        _ = services.AddFoundationCache();
        var provider = services.BuildServiceProvider();
        await using var disposeProvider = provider.ConfigureAwait(true);
        var cache = provider.GetRequiredService<IFusionCache>();
        var alpha = Create(cache, DataScope.ForTenant("alpha"));
        var beta = Create(cache, DataScope.ForTenant("beta"));
        var global = Create(cache, DataScope.Global);
        await alpha.SetAsync(1, new Projection { Name = "alpha" }, cancellation).ConfigureAwait(true);
        await beta.SetAsync(1, new Projection { Name = "beta" }, cancellation).ConfigureAwait(true);
        await global.SetAsync(1, new Projection { Name = "global" }, cancellation).ConfigureAwait(true);
        var copy = (await alpha.TryGetByIdAsync(1, cancellation).ConfigureAwait(true)).ShouldBeOfType<Projection>();
        copy.Name = "modified";
        ((await alpha.TryGetByIdAsync(1, cancellation).ConfigureAwait(true))?.Name).ShouldBe("alpha");
        ((await beta.TryGetByIdAsync(1, cancellation).ConfigureAwait(true))?.Name).ShouldBe("beta");
        ((await global.TryGetByIdAsync(1, cancellation).ConfigureAwait(true))?.Name).ShouldBe("global");
        new CacheNamespace("s", "c", "1", DataScope.ForTenant("a")).Key("b/c").ShouldNotBe(new CacheNamespace("s", "c", "1", DataScope.ForTenant("a/b")).Key("c"), StringComparer.Ordinal);
    }

    /// <summary>Independent hosts read Redis L2 values and the backplane invalidates warmed L1 entries.</summary>
    /// <returns>The verification task.</returns>
    [Fact]
    public async Task RedisBackplaneAndLocksWorkAcrossHosts()
    {
        var cancellation = TestContext.Current.CancellationToken;
        var redis = new RedisBuilder("redis:8-alpine").Build();
        await using var disposeRedis = redis.ConfigureAwait(true);
        await redis.StartAsync(cancellation).ConfigureAwait(true);
        var first = Build(redis.GetConnectionString());
        await using var disposeFirst = first.ConfigureAwait(true);
        var second = Build(redis.GetConnectionString());
        await using var disposeSecond = second.ConfigureAwait(true);
        var third = Build(redis.GetConnectionString());
        await using var disposeThird = third.ConfigureAwait(true);

        var firstCache = Create(first.GetRequiredService<IFusionCache>(), DataScope.ForTenant("alpha"));
        var secondCache = Create(second.GetRequiredService<IFusionCache>(), DataScope.ForTenant("alpha"));
        var thirdCache = Create(third.GetRequiredService<IFusionCache>(), DataScope.ForTenant("alpha"));
        var firstControl = Create(first.GetRequiredService<IFusionCache>(), DataScope.ForTenant("beta"));
        var secondControl = Create(second.GetRequiredService<IFusionCache>(), DataScope.ForTenant("beta"));
        var thirdControl = Create(third.GetRequiredService<IFusionCache>(), DataScope.ForTenant("beta"));

        // Establish the backplane subscription before measuring propagation.
        await firstCache.SetAsync(99, new Projection { Name = "handshake" }, cancellation).ConfigureAwait(true);
        ((await secondCache.TryGetByIdAsync(99, cancellation).ConfigureAwait(true))?.Name).ShouldBe("handshake");
        await firstCache.RemoveAsync(99, cancellation).ConfigureAwait(true);
        await WaitForNameAsync(secondCache, 99, expected: null, cancellation).ConfigureAwait(true);

        // A cold third host proves the shared value came from Redis L2, not a copied L1 entry.
        await firstCache.SetAsync(1, new Projection { Name = "one" }, cancellation).ConfigureAwait(true);
        ((await thirdCache.TryGetByIdAsync(1, cancellation).ConfigureAwait(true))?.Name).ShouldBe("one");

        // Warm the second host's L1, then let the first host update the same key. The second host must
        // reload the new value from the backplane-distributed L1 update, not serve its stale entry.
        ((await secondCache.TryGetByIdAsync(1, cancellation).ConfigureAwait(true))?.Name).ShouldBe("one");
        await firstControl.SetAsync(1, new Projection { Name = "control" }, cancellation).ConfigureAwait(true);
        ((await secondControl.TryGetByIdAsync(1, cancellation).ConfigureAwait(true))?.Name).ShouldBe("control");
        await firstCache.SetAsync(1, new Projection { Name = "two" }, cancellation).ConfigureAwait(true);
        await WaitForNameAsync(secondCache, 1, expected: "two", cancellation).ConfigureAwait(true);
        ((await secondControl.TryGetByIdAsync(1, cancellation).ConfigureAwait(true))?.Name).ShouldBe("control");

        // Removal invalidates the warmed L1 entry through the same backplane without touching the
        // independent tenant control key.
        await firstCache.RemoveAsync(1, cancellation).ConfigureAwait(true);
        await WaitForNameAsync(secondCache, 1, expected: null, cancellation).ConfigureAwait(true);
        ((await secondControl.TryGetByIdAsync(1, cancellation).ConfigureAwait(true))?.Name).ShouldBe("control");
        ((await thirdControl.TryGetByIdAsync(1, cancellation).ConfigureAwait(true))?.Name).ShouldBe("control");

        await using var firstScope = first.CreateAsyncScope();
        await using var secondScope = second.CreateAsyncScope();
        var name = new CacheNamespace("service", "locks", "1", DataScope.ForTenant("alpha"));
        var lease = await firstScope.ServiceProvider.GetRequiredService<ScopedDistributedLock>()
            .AcquireAsync(name, "same", TimeSpan.FromSeconds(2), cancellation).ConfigureAwait(true);
        await using var disposeLease = lease.ConfigureAwait(true);
        _ = (await Should.ThrowAsync<TimeoutException>(async () =>
        {
            var other = await secondScope.ServiceProvider.GetRequiredService<ScopedDistributedLock>()
                .AcquireAsync(name, "same", TimeSpan.Zero, cancellation).ConfigureAwait(true);
            await other.DisposeAsync().ConfigureAwait(true);
        }).ConfigureAwait(true)).ShouldBeOfType<TimeoutException>();
    }

    /// <summary>Without a backplane a shared Redis value is read once, while a warmed remote L1 stays stale.</summary>
    /// <returns>The verification task.</returns>
    [Fact]
    public async Task DisabledBackplaneSharesL2AndKeepsRemoteL1UntilItExpires()
    {
        var cancellation = TestContext.Current.CancellationToken;
        await using var redis = new RedisBuilder("redis:8-alpine").Build();
        await redis.StartAsync(cancellation).ConfigureAwait(true);
        var connection = redis.GetConnectionString();
        await using var first = BuildWithoutBackplane(connection);
        await using var second = BuildWithoutBackplane(connection);
        await using var third = BuildWithoutBackplane(connection);
        first.GetService<IFusionCacheBackplane>().ShouldBeNull();
        second.GetService<IFusionCacheBackplane>().ShouldBeNull();
        third.GetService<IFusionCacheBackplane>().ShouldBeNull();

        var firstCache = Create(first.GetRequiredService<IFusionCache>(), DataScope.ForTenant("alpha"));
        var loaderRuns = 0;
        var secondCache = Create(
            second.GetRequiredService<IFusionCache>(),
            DataScope.ForTenant("alpha"),
            (_, _) =>
            {
                _ = Interlocked.Increment(ref loaderRuns);
                return Task.FromResult<Projection?>(new Projection { Name = "loaded" });
            });
        var thirdCache = Create(third.GetRequiredService<IFusionCache>(), DataScope.ForTenant("alpha"));

        // A cold second host satisfies the first read from shared Redis L2 without running the loader.
        await firstCache.SetAsync(1, new Projection { Name = "one" }, cancellation).ConfigureAwait(true);
        var shared = await secondCache.GetOrSetByIdAsync(1, cancellation).ConfigureAwait(true);
        _ = shared.ShouldNotBeNull();
        shared.Name.ShouldBe("one");
        loaderRuns.ShouldBe(0);

        // The value is updated in Redis and a cold third host sees it, while the warmed second L1
        // remains on the previous value because no backplane invalidates another host's memory.
        await firstCache.SetAsync(1, new Projection { Name = "two" }, cancellation).ConfigureAwait(true);
        var current = await thirdCache.TryGetByIdAsync(1, cancellation).ConfigureAwait(true);
        _ = current.ShouldNotBeNull();
        current.Name.ShouldBe("two");
        await Task.Delay(TimeSpan.FromSeconds(1), cancellation).ConfigureAwait(true);
        var stale = await secondCache.TryGetByIdAsync(1, cancellation).ConfigureAwait(true);
        _ = stale.ShouldNotBeNull();
        stale.Name.ShouldBe("one");
        loaderRuns.ShouldBe(0);

        // Dropping the second host's own entry forces exactly one source load; the following read
        // is served from its refreshed L1 without another loader call.
        await secondCache.RemoveAsync(1, cancellation).ConfigureAwait(true);
        var loaded = await secondCache.GetOrSetByIdAsync(1, cancellation).ConfigureAwait(true);
        _ = loaded.ShouldNotBeNull();
        loaded.Name.ShouldBe("loaded");
        loaderRuns.ShouldBe(1);
        var again = await secondCache.GetOrSetByIdAsync(1, cancellation).ConfigureAwait(true);
        _ = again.ShouldNotBeNull();
        again.Name.ShouldBe("loaded");
        loaderRuns.ShouldBe(1);
    }

    /// <summary>A tenant-marked projection cannot enter another tenant's cache or a global namespace.</summary>
    /// <returns>The verification task.</returns>
    [Fact]
    public async Task TenantProjectionOwnershipIsChecked()
    {
        var services = new ServiceCollection();
        _ = services.AddFoundationCache();
        await using var provider = services.BuildServiceProvider();
        var cache = provider.GetRequiredService<IFusionCache>();
        var alpha = new GenericCacheService<TenantProjection, int>(cache, new CacheNamespace("service", "tenant-projection", "1", DataScope.ForTenant("alpha")), CacheJson.Default.TenantProjection, (_, _) => Task.FromResult<TenantProjection?>(new TenantProjection { TenantId = "beta" }), id => id.ToString(System.Globalization.CultureInfo.InvariantCulture), TimeSpan.FromMinutes(1));
        _ = (await Should.ThrowAsync<InvalidOperationException>(() => alpha.GetOrSetByIdAsync(1, TestContext.Current.CancellationToken)).ConfigureAwait(true)).ShouldBeOfType<InvalidOperationException>();
        _ = (await Should.ThrowAsync<InvalidOperationException>(() => alpha.SetAsync(1, new TenantProjection { TenantId = "beta" }, TestContext.Current.CancellationToken)).ConfigureAwait(true)).ShouldBeOfType<InvalidOperationException>();
        _ = Should.Throw<ArgumentException>(() => new GenericCacheService<TenantProjection, int>(cache, new CacheNamespace("service", "tenant-projection", "1", DataScope.Global), CacheJson.Default.TenantProjection, (_, _) => Task.FromResult<TenantProjection?>(null), id => id.ToString(System.Globalization.CultureInfo.InvariantCulture), TimeSpan.FromMinutes(1))).ShouldBeOfType<ArgumentException>();
    }

    private static async Task WaitForNameAsync(
        GenericCacheService<Projection, int> cache,
        int id,
        string? expected,
        CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        while (!string.Equals(
            (await cache.TryGetByIdAsync(id, deadline.Token).ConfigureAwait(false))?.Name,
            expected,
            StringComparison.Ordinal))
        {
            await Task.Delay(25, deadline.Token).ConfigureAwait(false);
        }
    }

    private static ServiceProvider Build(string connection)
    {
        var services = new ServiceCollection();
        _ = services.AddFoundationStandaloneRedis(connection);
        return services.BuildServiceProvider();
    }

    private static ServiceProvider BuildWithoutBackplane(string connection)
    {
        var services = new ServiceCollection();
        _ = services.AddStackExchangeRedisCache(options => options.Configuration = connection);
        _ = services.AddFoundationCache().WithDistributedCache(provider => provider.GetRequiredService<IDistributedCache>());
        return services.BuildServiceProvider();
    }

    private static GenericCacheService<Projection, int> Create(
        IFusionCache cache,
        DataScope scope,
        Func<int, CancellationToken, Task<Projection?>>? load = null) =>
        new(
            cache,
            new CacheNamespace("test-service", "projection", "1", scope),
            CacheJson.Default.Projection,
            load ?? ((_, _) => Task.FromResult<Projection?>(null)),
            id => id.ToString(System.Globalization.CultureInfo.InvariantCulture),
            TimeSpan.FromMinutes(1));

    /// <summary>A mutable projection used to verify cache copy isolation.</summary>
    public sealed class Projection
    {
        /// <summary>Gets or sets its display name.</summary>
        public string Name { get; set; } = string.Empty;
    }

    /// <summary>A tenant-owned read projection.</summary>
    public sealed class TenantProjection : ITenantScoped
    {
        /// <inheritdoc/>
        public string TenantId { get; set; } = string.Empty;
    }

    [JsonSerializable(typeof(Projection))]
    [JsonSerializable(typeof(TenantProjection))]
    private sealed partial class CacheJson : JsonSerializerContext;
}
