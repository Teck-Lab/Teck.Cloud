using FluentValidation;
using JasperFx;
using JasperFx.CodeGeneration;
using SharedKernel.Infrastructure.Messaging;
using SharedKernel.Infrastructure.MultiTenancy;
using Teck.Cloud.Commerce.Contracts;
using Wolverine.Configuration;
using Wolverine.ErrorHandling;
using Wolverine.Runtime.Handlers;

namespace Teck.Cloud.Commerce.Orders.Application.Orders.EventHandlers.IntegrationEvents;

/// <summary>Applies native failure policies only to the Orders license-state broker consumer.</summary>
public sealed class OrdersLicenseStateHandlerPolicy : IHandlerPolicy
{
    private static readonly TimeSpan[] TransientCooldowns =
    [
        TimeSpan.FromMilliseconds(100),
        TimeSpan.FromMilliseconds(250),
    ];

    /// <inheritdoc/>
    public void Apply(IReadOnlyList<HandlerChain> chains, GenerationRules rules, IServiceContainer container)
    {
        ArgumentNullException.ThrowIfNull(chains);
        foreach (var chain in chains)
        {
            if (!ReferenceEquals(chain.MessageType, typeof(LicenseStateEvent)))
            {
                continue;
            }

            IWithFailurePolicies failures = chain;
            _ = failures.OnException<ValidationException>().MoveToErrorQueue();
            _ = failures.OnException<TenantMessageScopeException>().MoveToErrorQueue();
            _ = failures.OnException<TenantDirectoryUnavailableException>().RetryWithCooldown(TransientCooldowns);
        }
    }
}
