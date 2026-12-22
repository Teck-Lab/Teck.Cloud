using System.Text.Json;
using ErrorOr;
using JasperFx;
using JasperFx.CodeGeneration;
using MemoryPack;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using OpenTelemetry;
using OpenTelemetry.Trace;
using SharedKernel.Core.Database;
using SharedKernel.Core.MultiTenancy;
using SharedKernel.Infrastructure.Hosting;
using SharedKernel.Infrastructure.Messaging;
using SharedKernel.Persistence.Caching;
using SharedKernel.Persistence.Database;
using Shouldly;
using Testcontainers.PostgreSql;
using Testcontainers.RabbitMq;
using Testcontainers.Redis;
using Wolverine;
using Wolverine.EntityFrameworkCore;
using Wolverine.ErrorHandling;
using Wolverine.RabbitMQ;
using Wolverine.Util;
using Xunit;
using ZiggyCreatures.Caching.Fusion;

namespace SharedKernel.Infrastructure.IntegrationTests;

/// <summary>Verifies real durable EF-to-local-to-RabbitMQ delivery and rollback.</summary>
[Collection(TelemetryGroup.Name)]
public sealed class MessagingTests
{
    internal const string JsonDurableExchange = "test-v1-durable";

    internal const string JsonDurableQueue = "test-v1-durable-queue";

    internal const string JsonDurableCopyQueue = "test-v1-durable-copy";

    /// <summary>Domain collection commits with writes; failures leave neither writes nor delivered events.</summary>
    /// <returns>The verification task.</returns>
    [Fact]
    public async Task TransactionsCollectEventsAndDeliverThroughRabbitMq()
    {
        var cancellation = TestContext.Current.CancellationToken;
        var database = new PostgreSqlBuilder("dhi.io/postgres:18.7-alpine@sha256:8bffc47fc01fbad9a7346bb6ec483363bbf1731bf21e2981e4f18630a10bac75").Build();
        await using var disposeDatabase = database.ConfigureAwait(true);
        var rabbit = new RabbitMqBuilder("dhi.io/rabbitmq:4.4.2@sha256:21134c1bdef2438223405f5d88ec6ee01b8bca8691d8a0ef106768fe2bd77db5").Build();
        await using var disposeRabbit = rabbit.ConfigureAwait(true);
        var redis = new RedisBuilder("dhi.io/redis:8.12.2-debian13-compat@sha256:c201e4e5f0c92fe9e092ab74941f8b483cccece7a9a9a9f4d913d950dd8275c5").Build();
        await using var disposeRedis = redis.ConfigureAwait(true);
        await Task.WhenAll(database.StartAsync(cancellation), rabbit.StartAsync(cancellation), redis.StartAsync(cancellation)).ConfigureAwait(true);
        using var host = BuildHost(database.GetConnectionString(), rabbit.GetConnectionString(), redis.GetConnectionString());
        await using (var scope = host.Services.CreateAsyncScope())
        {
            scope.ServiceProvider.GetRequiredService<OperationContext>().Initialize(DataScope.Global);
            _ = await scope.ServiceProvider.GetRequiredService<MessageDbContext>().Database.EnsureCreatedAsync(cancellation).ConfigureAwait(true);
        }

        await host.StartAsync(cancellation).ConfigureAwait(true);
        try
        {
            var bus = host.Services.GetRequiredService<IMessageBus>();
            var id = Guid.NewGuid();
            var cache = host.Services.GetRequiredService<IFusionCache>();
            await cache.SetAsync(CreatedLocallyHandler.CacheKey(id), "old", token: cancellation).ConfigureAwait(true);
            var success = await TelemetryEvidence.InvokeAsync(bus, id, cancellation).ConfigureAwait(true);
            success.IsError.ShouldBeFalse();
            success.Value.ShouldBe(id);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            deadline.CancelAfter(TimeSpan.FromSeconds(30));
            while (!await WasDeliveredAsync(host, id, deadline.Token).ConfigureAwait(true))
            {
                await Task.Delay(50, deadline.Token).ConfigureAwait(true);
            }

            host.Services.GetRequiredService<DeliveryAttempts>().Count(id).ShouldBe(2);
            await VerifyBrokerAsync(host, rabbit, database.GetConnectionString(), cancellation).ConfigureAwait(true);
            await VerifyTenantMessagesAsync(host, cancellation).ConfigureAwait(true);
            (await cache.TryGetAsync<string>(CreatedLocallyHandler.CacheKey(id), token: cancellation).ConfigureAwait(true)).HasValue.ShouldBeFalse();
            var failedId = Guid.NewGuid();
            await cache.SetAsync(CreatedLocallyHandler.CacheKey(failedId), "preserved", token: cancellation).ConfigureAwait(true);
            _ = (await Should.ThrowAsync<InvalidOperationException>(() => bus.InvokeAsync<ErrorOr<Guid>>(new CreateRecord(failedId, Fail: true), cancellation)).ConfigureAwait(true)).ShouldBeOfType<InvalidOperationException>();
            (await cache.TryGetAsync<string>(CreatedLocallyHandler.CacheKey(failedId), token: cancellation).ConfigureAwait(true)).Value.ShouldBe("preserved");
            await using var verify = host.Services.CreateAsyncScope();
            verify.ServiceProvider.GetRequiredService<OperationContext>().Initialize(DataScope.Global);
            var context = verify.ServiceProvider.GetRequiredService<MessageDbContext>();
            (await context.Set<StoredRecord>().AnyAsync(row => row.Id == failedId, cancellation).ConfigureAwait(true)).ShouldBeFalse();
            (await context.Set<Delivery>().AnyAsync(row => row.Id == failedId, cancellation).ConfigureAwait(true)).ShouldBeFalse();
            (await context.Set<Delivery>().CountAsync(row => row.Id == id, cancellation).ConfigureAwait(true)).ShouldBe(1);
        }
        finally
        {
            await host.StopAsync(cancellation).ConfigureAwait(true);
        }
    }

    /// <summary>Ordinary application saves retain outgoing messages across a broker outage and host restart.</summary>
    /// <returns>The verification task.</returns>
    [Fact]
    public async Task ApplicationSavesRecoverOutboxAfterRestart()
    {
        var cancellation = TestContext.Current.CancellationToken;
        await using var database = new PostgreSqlBuilder("dhi.io/postgres:18.7-alpine@sha256:8bffc47fc01fbad9a7346bb6ec483363bbf1731bf21e2981e4f18630a10bac75").Build();
        await using var rabbit = new RabbitMqBuilder("dhi.io/rabbitmq:4.4.2@sha256:21134c1bdef2438223405f5d88ec6ee01b8bca8691d8a0ef106768fe2bd77db5").Build();
        await using var redis = new RedisBuilder("dhi.io/redis:8.12.2-debian13-compat@sha256:c201e4e5f0c92fe9e092ab74941f8b483cccece7a9a9a9f4d913d950dd8275c5").Build();
        await Task.WhenAll(database.StartAsync(cancellation), rabbit.StartAsync(cancellation), redis.StartAsync(cancellation)).ConfigureAwait(true);
        var ids = new[] { Guid.NewGuid(), Guid.NewGuid() };
        IReadOnlyList<Envelope> pending;
        using (var host = BuildHost(database.GetConnectionString(), rabbit.GetConnectionString(), redis.GetConnectionString()))
        {
            await using (var setup = host.Services.CreateAsyncScope())
            {
                setup.ServiceProvider.GetRequiredService<OperationContext>().Initialize(DataScope.Global);
                _ = await setup.ServiceProvider.GetRequiredService<MessageDbContext>().Database.EnsureCreatedAsync(cancellation).ConfigureAwait(true);
            }

            await host.StartAsync(cancellation).ConfigureAwait(true);
            try
            {
                await rabbit.StopAsync(cancellation).ConfigureAwait(true);
                pending = await SaveWhileOfflineAsync(host, database.GetConnectionString(), ids, cancellation).ConfigureAwait(true);
            }
            finally
            {
                await host.StopAsync(cancellation).ConfigureAwait(true);
            }
        }

        await rabbit.StartAsync(cancellation).ConfigureAwait(true);
        using var recovered = BuildHost(database.GetConnectionString(), rabbit.GetConnectionString(), redis.GetConnectionString());
        await recovered.StartAsync(cancellation).ConfigureAwait(true);
        try
        {
            await VerifyRecoveredDeliveriesAsync(recovered, rabbit.GetConnectionString(), database, ids, pending, cancellation).ConfigureAwait(true);
        }
        finally
        {
            await recovered.StopAsync(cancellation).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// A JSON-routed v1 producer retains its committed outbox envelope across a broker outage and host
    /// restart. The restarted candidate must deliver exactly the persisted envelope identity and bytes,
    /// then commit one durable consumer effect from the original broker delivery.
    /// </summary>
    /// <returns>The verification task.</returns>
    [Fact]
    public async Task JsonContractProducerRecoversOutboxAfterRestart()
    {
        var cancellation = TestContext.Current.CancellationToken;
        await using var database = new PostgreSqlBuilder("dhi.io/postgres:18.7-alpine@sha256:8bffc47fc01fbad9a7346bb6ec483363bbf1731bf21e2981e4f18630a10bac75").Build();
        await using var rabbit = new RabbitMqBuilder("dhi.io/rabbitmq:4.4.2@sha256:21134c1bdef2438223405f5d88ec6ee01b8bca8691d8a0ef106768fe2bd77db5").Build();
        await using var redis = new RedisBuilder("dhi.io/redis:8.12.2-debian13-compat@sha256:c201e4e5f0c92fe9e092ab74941f8b483cccece7a9a9a9f4d913d950dd8275c5").Build();
        await Task.WhenAll(database.StartAsync(cancellation), rabbit.StartAsync(cancellation), redis.StartAsync(cancellation)).ConfigureAwait(true);
        var recordId = Guid.NewGuid();
        var pending = await ProduceJsonOutboxWhileOfflineAsync(database.GetConnectionString(), rabbit, redis.GetConnectionString(), recordId, cancellation).ConfigureAwait(true);
        await rabbit.StartAsync(cancellation).ConfigureAwait(true);
        using var recovered = BuildHost(database.GetConnectionString(), rabbit.GetConnectionString(), redis.GetConnectionString());
        await recovered.StartAsync(cancellation).ConfigureAwait(true);
        try
        {
            await VerifyRecoveredJsonDeliveryAsync(recovered, rabbit.GetConnectionString(), database.GetConnectionString(), recordId, pending, cancellation).ConfigureAwait(true);
        }
        finally
        {
            await recovered.StopAsync(cancellation).ConfigureAwait(true);
        }
    }

    internal static IHost BuildHost(string database, string rabbit, string redis, Action<IHostApplicationBuilder>? configure = null)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.AddFoundationHost(exportTelemetry: false);
        _ = builder.Services.AddSingleton<ActivityCapture>();
        _ = builder.Services.AddOpenTelemetry().WithTracing(tracing => tracing.AddProcessor(provider => new SimpleActivityExportProcessor(provider.GetRequiredService<ActivityCapture>())));
        _ = builder.Services.AddPersistenceFoundation();
        _ = builder.Services.AddFoundationStandaloneRedis(redis);
        _ = builder.Services.AddSingleton<ITenantDirectory, TestTenantDirectory>();
        _ = builder.Services.AddSingleton<DeliveryAttempts>();
        _ = builder.Services.AddScoped<IGenericWriteRepository<StoredRecord, Guid>, GenericWriteRepository<StoredRecord, Guid, MessageDbContext>>();
        _ = builder.Services.AddDbContextWithWolverineIntegration<MessageDbContext>(options => options.UseNpgsql(database), "messages");
        ConfigureWolverine(builder, database, rabbit);
        configure?.Invoke(builder);
        return builder.Build();
    }

    private static void ConfigureWolverine(HostApplicationBuilder builder, string database, string rabbit)
    {
        var output = Environment.GetEnvironmentVariable("TECK_CODEGEN_OUTPUT");
        _ = builder.UseWolverine(options =>
        {
            ConfigureCodeGeneration(options, output);
            ConfigureMessaging(options, database, rabbit);
            _ = options.Services.Configure<JasperFxOptions>(configuration =>
            {
                configuration.Production.ResourceAutoCreate = AutoCreate.All;
                configuration.Production.SourceCodeWritingEnabled = true;
                configuration.Production.GeneratedCodeOutputPath = output ?? Path.Combine(builder.Environment.ContentRootPath, ".artifacts", "wolverine-generated");
#if VERIFY_STATIC_HANDLERS
                configuration.Production.GeneratedCodeMode = TypeLoadMode.Static;
#else
                configuration.Production.GeneratedCodeMode = TypeLoadMode.Auto;
#endif
            });
        });
    }

    private static void ConfigureCodeGeneration(WolverineOptions options, string? output)
    {
        options.ApplicationAssembly = typeof(MessagingTests).Assembly;
        if (!string.IsNullOrEmpty(output))
        {
            options.CodeGeneration.GeneratedCodeOutputPath = output;
            options.CodeGeneration.SourceCodeWritingEnabled = true;
        }
#if VERIFY_STATIC_HANDLERS
        options.CodeGeneration.TypeLoadMode = TypeLoadMode.Static;
#else
        options.CodeGeneration.TypeLoadMode = TypeLoadMode.Auto;
#endif
        _ = options.Discovery.IncludeAssembly(typeof(MessagingTests).Assembly);
        _ = options.OnException<TimeoutException>().RetryWithCooldown(TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(100));
    }

    private static void ConfigureMessaging(WolverineOptions options, string database, string rabbit)
    {
        options.UseFoundationMessaging<MessageDbContext>(database, "messages");
        options.UseRequiredRabbitMq(new Uri(rabbit));
        _ = options.UseRabbitMq(new Uri(rabbit)).AutoProvision()
            .DeclareExchange("test-exchange", exchange =>
            {
                _ = exchange.BindQueue("test-deliveries");
                _ = exchange.BindQueue(BinaryOutboundProbe.QueueName);
            })
            .DeclareExchange(JsonDurableExchange, exchange =>
            {
                _ = exchange.BindQueue(JsonDurableQueue);
                _ = exchange.BindQueue(JsonDurableCopyQueue);
            })
            .DeclareExchange(JsonExchangeProbe.DesiredExchange, exchange => exchange.BindQueue(JsonExchangeProbe.DesiredExchange + "-wire"))
            .DeclareExchange(JsonExchangeProbe.StateExchange, exchange => exchange.BindQueue(JsonExchangeProbe.StateExchange + "-wire"));
        _ = options.ListenToRabbitQueue("test-deliveries").Sequential();
        _ = options.ListenToRabbitQueue(JsonDurableQueue).Sequential();
        options.RouteDomainEvent<CreatedLocally>("domain-events");
        options.RouteIntegrationEvent<PublishedExternally>("test-exchange");
        options.RouteDomainEvent<TenantRecordCreated>("tenant-events");
        options.RouteIntegrationEvent<TenantRecordPublished>("test-exchange");
        options.RouteJsonIntegrationEvent<JsonDesiredProbe>(JsonExchangeProbe.DesiredExchange);
        options.RouteJsonIntegrationEvent<JsonStateProbe>(JsonExchangeProbe.StateExchange);
        options.RouteJsonIntegrationEvent<JsonDurableProbe>(JsonDurableExchange);
    }

    private static async Task<IReadOnlyList<Envelope>> ProduceJsonOutboxWhileOfflineAsync(
        string database,
        RabbitMqContainer rabbit,
        string redis,
        Guid recordId,
        CancellationToken cancellation)
    {
        using var host = BuildHost(database, rabbit.GetConnectionString(), redis);
        var setup = host.Services.CreateAsyncScope();
        await using (setup.ConfigureAwait(true))
        {
            setup.ServiceProvider.GetRequiredService<OperationContext>().Initialize(DataScope.Global);
            _ = await setup.ServiceProvider.GetRequiredService<MessageDbContext>().Database.EnsureCreatedAsync(cancellation).ConfigureAwait(true);
        }

        await host.StartAsync(cancellation).ConfigureAwait(true);
        try
        {
            await rabbit.StopAsync(cancellation).ConfigureAwait(true);
            return await SaveJsonWhileOfflineAsync(host, database, recordId, cancellation).ConfigureAwait(true);
        }
        finally
        {
            await host.StopAsync(cancellation).ConfigureAwait(true);
        }
    }

    private static async Task VerifyRecoveredDeliveriesAsync(
        IHost recovered,
        string broker,
        PostgreSqlContainer database,
        Guid[] ids,
        IReadOnlyList<Envelope> pending,
        CancellationToken cancellation)
    {
        pending.Count.ShouldBe(ids.Length);
        await WaitForDeliveriesAsync(recovered, ids, cancellation).ConfigureAwait(true);
        await WaitForInboxHandledAsync(database.GetConnectionString(), [.. pending.Select(static envelope => envelope.Id)], cancellation).ConfigureAwait(true);
        await WaitForNoPendingOutgoingAsync(database.GetConnectionString(), cancellation).ConfigureAwait(true);

        var verify = recovered.Services.CreateAsyncScope();
        await using var disposeVerify = verify.ConfigureAwait(true);
        verify.ServiceProvider.GetRequiredService<OperationContext>().Initialize(DataScope.Global);
        var deliveries = await verify.ServiceProvider.GetRequiredService<MessageDbContext>()
            .Set<Delivery>()
            .Where(row => ids.Contains(row.Id))
            .ToListAsync(cancellation).ConfigureAwait(true);
        deliveries.Count.ShouldBe(ids.Length);
        deliveries.Select(row => row.Id).ShouldBe(ids, ignoreOrder: true);
        var attempts = recovered.Services.GetRequiredService<DeliveryAttempts>();
        foreach (var id in ids)
        {
            attempts.Count(id).ShouldBe(2);
        }

        var captured = await DrainExpectedAsync(broker, BinaryOutboundProbe.QueueName, pending.Count, cancellation).ConfigureAwait(true);
        captured.Count.ShouldBe(pending.Count);
        foreach (var envelope in pending)
        {
            var matches = captured.Where(message => message.MessageId == envelope.Id).ToArray();
            _ = matches.ShouldHaveSingleItem("The recovered broker envelope identity must equal the persisted outbox identity.");
            matches[0].MessageType.ShouldBe(typeof(PublishedExternally).ToMessageTypeName());
            matches[0].ContentType.ShouldBe("binary/memorypack");
            var persisted = envelope.Data.ShouldNotBeNull();
            matches[0].Body.AsSpan().SequenceEqual(persisted).ShouldBeTrue(
                "The broker bytes must be exactly the payload persisted in the outbox envelope.");
        }
    }

    private static async Task VerifyRecoveredJsonDeliveryAsync(
        IHost recovered,
        string broker,
        string database,
        Guid recordId,
        IReadOnlyList<Envelope> pending,
        CancellationToken cancellation)
    {
        pending.Count.ShouldBe(1);
        var persisted = pending[0];
        await WaitForDeliveriesAsync(recovered, [recordId], cancellation).ConfigureAwait(true);
        await WaitForInboxHandledAsync(database, [persisted.Id], cancellation).ConfigureAwait(true);
        await WaitForNoPendingOutgoingAsync(database, cancellation).ConfigureAwait(true);
        recovered.Services.GetRequiredService<DeliveryAttempts>().Count(recordId).ShouldBe(2);

        var verify = recovered.Services.CreateAsyncScope();
        await using var disposeVerify = verify.ConfigureAwait(true);
        verify.ServiceProvider.GetRequiredService<OperationContext>().Initialize(DataScope.Global);
        var deliveries = await verify.ServiceProvider.GetRequiredService<MessageDbContext>()
            .Set<Delivery>()
            .Where(row => row.Id == recordId)
            .CountAsync(cancellation).ConfigureAwait(true);
        deliveries.ShouldBe(1);

        var captured = await DrainExpectedAsync(broker, JsonDurableCopyQueue, 1, cancellation).ConfigureAwait(true);
        captured.Count.ShouldBe(1);
        captured[0].MessageId.ShouldBe(persisted.Id);
        captured[0].MessageType.ShouldBe(typeof(JsonDurableProbe).ToMessageTypeName());
        captured[0].ContentType.ShouldBe("application/json");
        var payload = persisted.Data.ShouldNotBeNull();
        captured[0].Body.AsSpan().SequenceEqual(payload).ShouldBeTrue(
            "The recovered JSON broker bytes must be exactly the payload persisted in the outbox envelope.");
    }

    private static async Task<IReadOnlyList<BrokerQueueProbe.Envelope>> DrainExpectedAsync(
        string broker,
        string queue,
        int expected,
        CancellationToken cancellation)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(45));
        var captured = new List<BrokerQueueProbe.Envelope>();
        while (captured.Count < expected)
        {
            captured.AddRange(await BrokerQueueProbe.DrainAsync(broker, queue, deadline.Token).ConfigureAwait(false));
            if (captured.Count < expected)
            {
                await Task.Delay(50, deadline.Token).ConfigureAwait(false);
            }
        }

        return captured;
    }

    private static async Task WaitForDeliveriesAsync(IHost host, Guid[] ids, CancellationToken cancellation)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(45));
        foreach (var id in ids)
        {
            while (!await WasDeliveredAsync(host, id, deadline.Token).ConfigureAwait(true))
            {
                await Task.Delay(50, deadline.Token).ConfigureAwait(true);
            }
        }
    }

    private static async Task WaitForInboxHandledAsync(string database, Guid[] ids, CancellationToken cancellation)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(45));
        var connection = new NpgsqlConnection(database);
        await using var disposeConnection = connection.ConfigureAwait(false);
        await connection.OpenAsync(deadline.Token).ConfigureAwait(false);
        var command = new NpgsqlCommand("SELECT count(*) FROM messages.wolverine_incoming_envelopes WHERE id = ANY(@ids) AND status = 'Handled'", connection);
        await using var disposeCommand = command.ConfigureAwait(false);
        _ = command.Parameters.AddWithValue(nameof(ids), ids);
        while ((long)(await command.ExecuteScalarAsync(deadline.Token).ConfigureAwait(false))! != ids.Length)
        {
            await Task.Delay(50, deadline.Token).ConfigureAwait(false);
        }
    }

    private static async Task WaitForNoPendingOutgoingAsync(string database, CancellationToken cancellation)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(45));
        while (await InboxDuplicateProbe.CountPendingOutgoingAsync(database, deadline.Token).ConfigureAwait(true) != 0)
        {
            await Task.Delay(50, deadline.Token).ConfigureAwait(true);
        }
    }

    private static async Task VerifyBrokerAsync(IHost host, RabbitMqContainer rabbit, string database, CancellationToken cancellation)
    {
        var queues = await rabbit.ExecAsync(["rabbitmqctl", "list_queues", "name"], cancellation).ConfigureAwait(false);
        queues.ExitCode.ShouldBe(0);
        queues.Stdout.ShouldContain("wolverine.control.", Case.Sensitive);
        await InboxDuplicateProbe.VerifyAsync(host, rabbit.GetConnectionString(), database, cancellation).ConfigureAwait(false);
        await BinaryInboxProbe.VerifyAsync(host, rabbit.GetConnectionString(), database, cancellation).ConfigureAwait(false);
        await BinaryOutboundProbe.VerifyAsync(host, rabbit.GetConnectionString(), cancellation).ConfigureAwait(false);
        await JsonExchangeProbe.VerifyAsync(host, rabbit.GetConnectionString(), cancellation).ConfigureAwait(false);
        await TelemetryEvidence.VerifyAsync(host, cancellation).ConfigureAwait(false);
    }

    private static async Task<IReadOnlyList<Envelope>> SaveWhileOfflineAsync(IHost host, string database, Guid[] ids, CancellationToken cancellation)
    {
        var scope = host.Services.CreateAsyncScope();
        await using var disposescope = scope.ConfigureAwait(false);
        scope.ServiceProvider.GetRequiredService<OperationContext>().Initialize(DataScope.Global);
        var context = scope.ServiceProvider.GetRequiredService<MessageDbContext>();
        var unit = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
        unit.ShouldBeSameAs(context);
        foreach (var id in ids)
        {
            var record = new StoredRecord(id);
            record.AddDomainEvent(new CreatedLocally { RecordId = id });
            _ = context.Add(record);
            (await unit.SaveChangesAsync(cancellation).ConfigureAwait(false) > 0).ShouldBeTrue();
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        Envelope[] result = [];
        while (true)
        {
            var pending = await InboxDuplicateProbe.ReadPendingOutgoingAsync(database, deadline.Token).ConfigureAwait(false);
            var published = pending.Where(envelope => string.Equals(envelope.MessageType, typeof(PublishedExternally).ToMessageTypeName(), StringComparison.Ordinal)).ToArray();
            if (published.Length >= ids.Length)
            {
                // Ordinary outbox envelopes use the foundation default, while InboxDuplicateProbe keeps the JSON path.
                published.ShouldAllBe(static envelope => string.Equals(envelope.ContentType, "binary/memorypack", StringComparison.Ordinal));
                published.Select(static envelope => MemoryPackSerializer.Deserialize<PublishedExternally>(envelope.Data!)!.RecordId).ShouldBe(ids, ignoreOrder: true);
                result = published;
                break;
            }

            await Task.Delay(50, deadline.Token).ConfigureAwait(false);
        }

        var verify = host.Services.CreateAsyncScope();
        await using var disposeverify = verify.ConfigureAwait(false);
        verify.ServiceProvider.GetRequiredService<OperationContext>().Initialize(DataScope.Global);
        var read = verify.ServiceProvider.GetRequiredService<MessageDbContext>();
        (await read.Set<StoredRecord>().CountAsync(cancellation).ConfigureAwait(false)).ShouldBe(ids.Length);
        (await read.Set<Delivery>().ToListAsync(cancellation).ConfigureAwait(false)).ShouldBeEmpty();
        return result;
    }

    private static async Task<IReadOnlyList<Envelope>> SaveJsonWhileOfflineAsync(IHost host, string database, Guid recordId, CancellationToken cancellation)
    {
        var scope = host.Services.CreateAsyncScope();
        await using var disposeScope = scope.ConfigureAwait(false);
        scope.ServiceProvider.GetRequiredService<OperationContext>().Initialize(DataScope.Global);
        var context = scope.ServiceProvider.GetRequiredService<MessageDbContext>();
        var outbox = scope.ServiceProvider.GetRequiredService<IDbContextOutbox>();
        outbox.Enroll(context);
        outbox.TenantId = null;
        _ = context.Add(new StoredRecord(recordId));
        await outbox.PublishAsync(new JsonDurableProbe { RecordId = recordId }).ConfigureAwait(false);
        await outbox.SaveChangesAndFlushMessagesAsync(cancellation).ConfigureAwait(false);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        Envelope[] result = [];
        while (true)
        {
            var pending = await InboxDuplicateProbe.ReadPendingOutgoingAsync(database, deadline.Token).ConfigureAwait(false);
            var published = pending.Where(envelope => string.Equals(envelope.MessageType, typeof(JsonDurableProbe).ToMessageTypeName(), StringComparison.Ordinal)).ToArray();
            if (published.Length == 1)
            {
                published[0].ContentType.ShouldBe("application/json");
                var payload = published[0].Data.ShouldNotBeNull();
                using var document = JsonDocument.Parse(payload);
                document.RootElement.GetProperty("recordId").GetGuid().ShouldBe(recordId);
                result = published;
                break;
            }

            await Task.Delay(50, deadline.Token).ConfigureAwait(false);
        }

        var verify = host.Services.CreateAsyncScope();
        await using var disposeVerify = verify.ConfigureAwait(false);
        verify.ServiceProvider.GetRequiredService<OperationContext>().Initialize(DataScope.Global);
        var read = verify.ServiceProvider.GetRequiredService<MessageDbContext>();
        (await read.Set<StoredRecord>().CountAsync(cancellation).ConfigureAwait(false)).ShouldBe(1);
        (await read.Set<Delivery>().ToListAsync(cancellation).ConfigureAwait(false)).ShouldBeEmpty();
        return result;
    }

    private static async Task VerifyTenantMessagesAsync(IHost host, CancellationToken cancellation)
    {
        var bus = host.Services.GetRequiredService<IMessageBus>();
        var alpha = new CreateTenantRecord(Guid.NewGuid(), "alpha");
        var beta = new CreateTenantRecord(Guid.NewGuid(), "beta");
        var results = await Task.WhenAll(bus.InvokeForTenantAsync<ErrorOr<Guid>>("alpha", alpha, cancellation), bus.InvokeForTenantAsync<ErrorOr<Guid>>("beta", beta, cancellation)).ConfigureAwait(false);
        foreach (var result in results)
        {
            result.IsError.ShouldBeFalse();
        }

        _ = (await Should.ThrowAsync<InvalidOperationException>(() => bus.InvokeForTenantAsync<ErrorOr<Guid>>("inactive", new CreateTenantRecord(Guid.NewGuid(), "inactive"), cancellation)).ConfigureAwait(false)).ShouldBeOfType<InvalidOperationException>();
        _ = (await Should.ThrowAsync<InvalidOperationException>(() => bus.InvokeAsync<ErrorOr<Guid>>(new CreateTenantRecord(Guid.NewGuid(), "alpha"), new DeliveryOptions { TenantId = "beta" }, cancellation)).ConfigureAwait(false)).ShouldBeOfType<InvalidOperationException>();
        _ = (await Should.ThrowAsync<InvalidOperationException>(() => bus.InvokeAsync<ErrorOr<Guid>>(new CreateTenantRecord(Guid.NewGuid(), "alpha"), cancellation)).ConfigureAwait(false)).ShouldBeOfType<InvalidOperationException>();
        var scope = host.Services.CreateAsyncScope();
        await using var disposeScope = scope.ConfigureAwait(false);
        scope.ServiceProvider.GetRequiredService<OperationContext>().Initialize(DataScope.ForTenant("alpha"));
        var records = await scope.ServiceProvider.GetRequiredService<MessageDbContext>().Set<TenantRecord>().ToListAsync(cancellation).ConfigureAwait(false);
        records.ShouldHaveSingleItem().Id.ShouldBe(alpha.Id);
        await VerifyTenantReceiptsAsync(host, alpha.Id, beta.Id, cancellation).ConfigureAwait(false);
    }

    private static async Task VerifyTenantReceiptsAsync(IHost host, Guid alpha, Guid beta, CancellationToken cancellation)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        foreach (var (tenant, id) in new[] { ("alpha", alpha), ("beta", beta) })
        {
            var scope = host.Services.CreateAsyncScope();
            await using var disposeScope = scope.ConfigureAwait(false);
            scope.ServiceProvider.GetRequiredService<OperationContext>().Initialize(DataScope.ForTenant(tenant));
            var context = scope.ServiceProvider.GetRequiredService<MessageDbContext>();
            while (!await context.Set<TenantReceipt>().AnyAsync(receipt => receipt.Id == id, deadline.Token).ConfigureAwait(false))
            {
                await Task.Delay(50, deadline.Token).ConfigureAwait(false);
            }

            var receipt = (await context.Set<TenantReceipt>().ToListAsync(deadline.Token).ConfigureAwait(false)).ShouldHaveSingleItem();
            receipt.TenantId.ShouldBe(tenant);
            receipt.Id.ShouldBe(id);
        }
    }

    private static async Task<bool> WasDeliveredAsync(IHost host, Guid id, CancellationToken cancellation)
    {
        var scope = host.Services.CreateAsyncScope();
        await using var disposeScope = scope.ConfigureAwait(false);
        scope.ServiceProvider.GetRequiredService<OperationContext>().Initialize(DataScope.Global);
        return await scope.ServiceProvider.GetRequiredService<MessageDbContext>().Set<Delivery>()
            .AnyAsync(row => row.Id == id, cancellation).ConfigureAwait(false);
    }
}
