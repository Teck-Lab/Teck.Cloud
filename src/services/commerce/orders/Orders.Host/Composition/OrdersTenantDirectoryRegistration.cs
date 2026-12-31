using SharedKernel.Core.MultiTenancy;

namespace Teck.Cloud.Commerce.Orders.Host.Composition;

/// <summary>Wraps the configured tenant directory at the Orders host composition edge.</summary>
internal static class OrdersTenantDirectoryRegistration
{
    internal static void AddOrdersTenantDirectory(IServiceCollection services)
    {
        var inner = services.LastOrDefault(descriptor => descriptor.ServiceType == typeof(ITenantDirectory))
            ?? throw new InvalidOperationException("Orders requires a registered tenant directory.");
        _ = services.Remove(inner);

        if (inner.Lifetime == ServiceLifetime.Singleton && inner.ImplementationInstance is ITenantDirectory instance)
        {
            _ = services.AddSingleton<ITenantDirectory>(new OrdersTenantDirectory(instance));
            return;
        }

        if (inner.Lifetime == ServiceLifetime.Singleton && inner.ImplementationFactory is { } factory)
        {
            _ = services.AddSingleton<ITenantDirectory>(provider => new OrdersTenantDirectory(CreateInner(provider, factory)));
            return;
        }

        if (inner.Lifetime == ServiceLifetime.Scoped && inner.ImplementationFactory is { } scopedFactory)
        {
            _ = services.AddScoped<ITenantDirectory>(provider => new OrdersTenantDirectory(CreateInner(provider, scopedFactory)));
            return;
        }

        if (inner.Lifetime == ServiceLifetime.Transient && inner.ImplementationFactory is { } transientFactory)
        {
            _ = services.AddTransient<ITenantDirectory>(provider => new OrdersTenantDirectory(CreateInner(provider, transientFactory)));
            return;
        }

        if (inner.ImplementationType is { } implementationType)
        {
            services.Add(new ServiceDescriptor(
                typeof(ITenantDirectory),
                provider => new OrdersTenantDirectory(
                    (ITenantDirectory)ActivatorUtilities.CreateInstance(provider, implementationType)),
                inner.Lifetime));
            return;
        }

        throw new InvalidOperationException("Orders could not resolve its registered tenant directory descriptor.");
    }

    private static ITenantDirectory CreateInner(IServiceProvider provider, Func<IServiceProvider, object?> factory) =>
        factory(provider) as ITenantDirectory
        ?? throw new InvalidOperationException("Orders could not resolve its registered tenant directory.");
}
