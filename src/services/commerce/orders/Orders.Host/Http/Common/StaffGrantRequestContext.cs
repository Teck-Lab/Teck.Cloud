using Teck.Cloud.Commerce.Orders.Application.Orders.Ports;

namespace Teck.Cloud.Commerce.Orders.Host.Http.Common;

/// <summary>Carries the request-scoped staff grant scope resolved by the guard into a bounded discovery endpoint.</summary>
internal static class StaffGrantRequestContext
{
    private static readonly object Key = new();

    internal static void Set(HttpContext context, StaffGrantScope scope)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(scope);
        context.Items[Key] = scope;
    }

    internal static StaffGrantScope Require(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.Items.TryGetValue(Key, out var value) && value is StaffGrantScope scope
            ? scope
            : throw new InvalidOperationException("A staff discovery endpoint requires the resolved grant scope.");
    }
}
