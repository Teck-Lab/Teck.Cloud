using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using SharedKernel.Core.Events;
using SharedKernel.Core.MultiTenancy;
using SharedKernel.Infrastructure.Health;
using SharedKernel.Persistence.Database;
using Wolverine;
using Wolverine.MemoryPack;
using Wolverine.Postgresql;
using Wolverine.RabbitMQ;
using Wolverine.Runtime.Serialization;

namespace SharedKernel.Infrastructure.Messaging;

/// <summary>Explicit durable local and external routing; no catch-all broker publication.</summary>
public static class MessagingExtensions
{
    /// <summary>Configures a durable PostgreSQL inbox/outbox, EF event collection and MemoryPack as the default message serializer.</summary>
    /// <typeparam name="TWrite">The concrete service write context.</typeparam>
    /// <param name="options">Wolverine options.</param>
    /// <param name="connectionString">Write-capable service database connection.</param>
    /// <param name="schema">Service-owned messaging schema.</param>
    public static void UseFoundationMessaging<TWrite>(this WolverineOptions options, string connectionString, string schema)
        where TWrite : WriteDbContext
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        ArgumentException.ThrowIfNullOrWhiteSpace(schema);

        options.UseFoundationDurability();
        options.UseMemoryPackSerialization();
        _ = options.UseFoundationValidation();
        _ = options.PersistMessagesWithPostgresql(connectionString, schema);
        options.UseFoundationEfTransactions<TWrite>();
        _ = options.Services.AddHealthChecks().AddNpgSql(connectionString, name: "postgres-messaging", tags: FoundationHealthChecks.DependencyTags, timeout: TimeSpan.FromSeconds(5));

        // Middleware and EF must share the same scoped identity, not separate inlined instances.
        _ = options.CodeGeneration.AlwaysUseServiceLocationFor<OperationContext>();
        options.Policies.AddMiddleware(typeof(TenantMessageMiddleware), chain => typeof(ITenantMessage).IsAssignableFrom(chain.MessageType));
        options.Policies.AddMiddleware(typeof(GlobalMessageMiddleware), chain => typeof(IGlobalMessage).IsAssignableFrom(chain.MessageType));
        options.Policies.UseDurableOutboxOnAllSendingEndpoints();
        options.Policies.UseDurableInboxOnAllListeners();
    }

    /// <summary>Retains the physical envelope identity and storage profile without relaxing broker tenant checks.</summary>
    /// <param name="options">Wolverine options.</param>
    public static void UseFoundationDurability(this WolverineOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var durability = options.Durability;
        durability.MessageIdentity = MessageIdentity.IdOnly;
        durability.AlwaysProvisionOptionalSchemaObjects = false;
        durability.InboxStaleTime = null;
        durability.OutboxStaleTime = null;
        durability.DeadLetterQueueExpirationEnabled = false;
        durability.EnableInboxPartitioning = false;
        durability.AlwaysMakeScheduledMessagesDurable = false;
        durability.ScheduledJobMaxBatchesPerPoll = 1;
        durability.MessageDeduplicationMode = MessageDeduplicationMode.None;
        durability.EnableDeduplicatedResponses = false;
        durability.CompressAgentCommands = false;
        options.EnableRelayOfUserName = false;
    }

    /// <summary>Enables a required broker and RabbitMQ coordination between Wolverine nodes.</summary>
    /// <param name="options">Wolverine options.</param>
    /// <param name="broker">The secret-supplied RabbitMQ URI.</param>
    /// <exception cref="ArgumentException">The broker URI has an unsupported scheme.</exception>
    public static void UseRequiredRabbitMq(this WolverineOptions options, Uri broker)
    {
        ArgumentNullException.ThrowIfNull(broker);
        if (broker.Scheme is not ("amqp" or "amqps"))
        {
            throw new ArgumentException("RabbitMQ requires an amqp or amqps URI.", nameof(broker));
        }

        _ = options.UseRabbitMq(broker)
            .ConfigureListeners(static listener => listener.DoNotDrainWaitForPrefetch())
            .EnableWolverineControlQueues();

        // Control queues are system endpoints, outside the application listener policy.
        if (options.Transports.NodeControlEndpoint is Wolverine.RabbitMQ.Internal.RabbitMqQueue control)
        {
            control.DrainWaitForPrefetch = false;
        }

        _ = options.Services.AddSingleton(_ => new RabbitMqHealthConnection(broker));
    }

    /// <summary>Routes a domain event to a durable in-process queue.</summary>
    /// <typeparam name="TEvent">The service-local event.</typeparam>
    /// <param name="options">Wolverine options.</param>
    /// <param name="queue">The local queue name.</param>
    public static void RouteDomainEvent<TEvent>(this WolverineOptions options, string queue)
        where TEvent : IDomainEvent
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(queue);
        _ = options.PublishMessage<TEvent>().ToLocalQueue(queue);
    }

    /// <summary>Routes a separate integration contract to a durable RabbitMQ exchange.</summary>
    /// <typeparam name="TEvent">The integration contract.</typeparam>
    /// <param name="options">Wolverine options.</param>
    /// <param name="exchange">The explicit exchange name.</param>
    /// <exception cref="InvalidOperationException">A domain event is also marked as an integration event.</exception>
    public static void RouteIntegrationEvent<TEvent>(this WolverineOptions options, string exchange)
        where TEvent : IIntegrationEvent
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(exchange);
        if (typeof(IDomainEvent).IsAssignableFrom(typeof(TEvent)))
        {
            throw new InvalidOperationException("Translate domain events into separate integration contracts.");
        }

        _ = options.PublishMessage<TEvent>().ToRabbitExchange(exchange).UseDurableOutbox();
    }

    /// <summary>Routes a v1 integration contract to RabbitMQ while keeping its JSON wire contract.</summary>
    /// <typeparam name="TEvent">The integration contract.</typeparam>
    /// <param name="options">Wolverine options.</param>
    /// <param name="exchange">The explicit exchange name.</param>
    /// <param name="jsonOptions">Optional exact JSON options; defaults to the web profile.</param>
    /// <exception cref="InvalidOperationException">A domain event is also marked as an integration event.</exception>
    public static void RouteJsonIntegrationEvent<TEvent>(
        this WolverineOptions options,
        string exchange,
        JsonSerializerOptions? jsonOptions = null)
        where TEvent : IIntegrationEvent
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(exchange);
        if (typeof(IDomainEvent).IsAssignableFrom(typeof(TEvent)))
        {
            throw new InvalidOperationException("Translate domain events into separate integration contracts.");
        }

        _ = options.PublishMessage<TEvent>()
            .ToRabbitExchange(exchange)
            .UseDurableOutbox()
            .DefaultSerializer(new SystemTextJsonSerializer(jsonOptions ?? new JsonSerializerOptions(JsonSerializerDefaults.Web)));
    }
}
