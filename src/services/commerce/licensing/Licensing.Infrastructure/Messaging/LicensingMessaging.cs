using Microsoft.EntityFrameworkCore;
using SharedKernel.Core.MultiTenancy;
using SharedKernel.Infrastructure.Messaging;
using Teck.Cloud.Commerce.Contracts;
using Teck.Cloud.Commerce.Licensing.Infrastructure.Database;
using Wolverine;
using Wolverine.ErrorHandling;
using Wolverine.RabbitMQ;
using OrdersRpc = Teck.Cloud.Commerce.Orders.V2;

namespace Teck.Cloud.Commerce.Licensing.Infrastructure.Messaging;

/// <summary>Configures Licensing event delivery and persistence.</summary>
public static class LicensingMessaging
{
    /// <summary>Registers the outbox, broker routes and consumers.</summary>
    /// <param name="options">Host Wolverine options.</param>
    /// <param name="writeConnection">Write database connection.</param>
    /// <param name="messagingSchema">Outbox schema.</param>
    /// <param name="broker">RabbitMQ address.</param>
    public static void ConfigureLicensingMessaging(this WolverineOptions options, string writeConnection, string messagingSchema, Uri broker)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.UseFoundationMessaging<LicensingWriteDbContext>(writeConnection, messagingSchema);
        _ = options.CodeGeneration.AlwaysUseServiceLocationFor<ITenantDirectory>();
        _ = options.CodeGeneration.AlwaysUseServiceLocationFor<OrdersRpc.Orders.OrdersClient>();
        options.UseRequiredRabbitMq(broker);
        options.RouteJsonIntegrationEvent<LicenseStateEvent>(CommerceMessaging.LicenseState);
        _ = options.ListenToRabbitQueue(CommerceMessaging.LicenseDesired);
        _ = options.UseRabbitMq(broker).AutoProvision()
            .DeclareExchange(CommerceMessaging.LicenseDesired, exchange => exchange.BindQueue(CommerceMessaging.LicenseDesired));
        _ = options.OnException<DbUpdateConcurrencyException>()
            .RetryWithCooldown(TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(250), TimeSpan.FromSeconds(1));
        _ = options.OnException<DbUpdateException>()
            .RetryWithCooldown(TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(250), TimeSpan.FromSeconds(1));
    }
}
