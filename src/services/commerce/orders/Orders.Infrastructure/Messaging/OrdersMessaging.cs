using SharedKernel.Core.MultiTenancy;
using SharedKernel.Infrastructure.Messaging;
using Teck.Cloud.Commerce.Contracts;
using Teck.Cloud.Commerce.Orders.Application.Orders.Ports;
using Teck.Cloud.Commerce.Orders.Infrastructure.Database;
using Wolverine;
using Wolverine.RabbitMQ;

namespace Teck.Cloud.Commerce.Orders.Infrastructure.Messaging;

/// <summary>Configures Orders event delivery and persistence.</summary>
public static class OrdersMessaging
{
    /// <summary>Registers the outbox, broker routes and consumers.</summary>
    /// <param name="options">Host Wolverine options.</param>
    /// <param name="writeConnection">Write database connection.</param>
    /// <param name="messagingSchema">Outbox schema.</param>
    /// <param name="broker">RabbitMQ address.</param>
    public static void ConfigureOrdersMessaging(this WolverineOptions options, string writeConnection, string messagingSchema, Uri broker)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.UseFoundationMessaging<OrdersWriteDbContext>(writeConnection, messagingSchema);
        _ = options.CodeGeneration.AlwaysUseServiceLocationFor<ITenantDirectory>();
        _ = options.CodeGeneration.AlwaysUseServiceLocationFor<IStaffOrganizationDirectory>();
        options.UseRequiredRabbitMq(broker);
        options.RouteJsonIntegrationEvent<LicenseDesiredEvent>(CommerceMessaging.LicenseDesired);
        _ = options.ListenToRabbitQueue(CommerceMessaging.LicenseState)
            .DeadLetterQueueing(new DeadLetterQueue(CommerceMessaging.LicenseState + "-errors", DeadLetterQueueMode.WolverineStorage))
            .UseDurableInbox();
        _ = options.Discovery.IncludeAssembly(typeof(Teck.Cloud.Commerce.Orders.Application.Orders.EventHandlers.IntegrationEvents.LicenseStateHandler).Assembly);
        _ = options.Discovery.IncludeAssembly(typeof(LicenseDesiredEvent).Assembly);
    }
}
