using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Teck.Cloud.Commerce.Orders.Application.Catalog.Features.GetAdminCatalog.V1;
using Wolverine;

namespace Commerce.IntegrationTests.Infrastructure;

/// <summary>
/// Fixture-only request marker and message-bus decorator proving direct staff catalog
/// denials never dispatch the query while an authorized request dispatches once.
/// </summary>
#pragma warning disable SA1202, SA1204 // Member order keeps the dispatch witness's static helpers near their state.
internal sealed partial class CommerceCatalogDispatchWitness
{
    internal const string RequestHeader = "x-test-catalog-dispatch-scope";

    private const string MarkerItemKey = "teck.test.catalog-dispatch-marker";

#pragma warning disable IDE0028 // Dictionary requires an ordinal comparer.
    private readonly Dictionary<string, DispatchMarker> _pending = new(StringComparer.Ordinal);
#pragma warning restore IDE0028

    [GeneratedRegex("^/v1/admin/commerce/tenants/[^/]+/catalog$", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex StaffCatalogPath { get; }

    /// <summary>Decorates the final Orders service collection without changing the bus lifetime or behavior.</summary>
    /// <param name="services">The Orders host service collection.</param>
    internal void Attach(IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        _ = services.AddHttpContextAccessor();
        _ = services.AddSingleton<IStartupFilter>(new RequestFilter(this));
        DecorateMessageBus(services);
    }

    /// <summary>Sends one marked request and requires marker ingress plus normal completion.</summary>
    /// <param name="http">The Orders HTTP client.</param>
    /// <param name="method">The exact HTTP method.</param>
    /// <param name="path">The exact request path.</param>
    /// <param name="token">The Orders bearer token, or null.</param>
    /// <param name="body">The JSON body, or null.</param>
    /// <param name="cancellationToken">Operation cancellation.</param>
    /// <returns>The response and authenticated marker.</returns>
    /// <exception cref="InvalidOperationException">The marked request did not pass the fixture marker filter.</exception>
    internal async Task<(ApiResponse Response, DispatchMarker Marker)> SendMarkedAsync(
        CommerceHttp http,
        HttpMethod method,
        string path,
        HttpBearer? token,
        JsonNode? body,
        CancellationToken cancellationToken)
    {
        var scope = Guid.NewGuid().ToString("N");
        var marker = new DispatchMarker();
        lock (_pending)
        {
            _pending.Add(scope, marker);
        }

        try
        {
            var response = await http.SendAsync(
                method,
                path,
                token,
                body,
                cancellationToken,
                new Dictionary<string, string>(StringComparer.Ordinal) { [RequestHeader] = scope }).ConfigureAwait(false);
            if (!marker.Attached)
            {
                throw new InvalidOperationException("The marked Orders request did not enter the fixture catalog marker filter.");
            }

            await marker.Completed.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
            return (response, marker);
        }
        finally
        {
            lock (_pending)
            {
                _ = _pending.Remove(scope);
            }
        }
    }

    private static void Record(HttpContext? http)
    {
        if (http?.Items[MarkerItemKey] is DispatchMarker marker)
        {
            marker.Increment();
        }
    }

    private static void DecorateMessageBus(IServiceCollection services)
    {
        var descriptor = services.LastOrDefault(static service => service.ServiceType == typeof(IMessageBus))
            ?? throw new InvalidOperationException("Orders fixture found no IMessageBus registration to decorate.");
        _ = services.Remove(descriptor);
        services.Add(new ServiceDescriptor(typeof(IMessageBus), provider => CreateBus(provider, descriptor), descriptor.Lifetime));
    }

    private static IMessageBus CreateBus(IServiceProvider provider, ServiceDescriptor descriptor)
    {
        var inner = CreateInnerBus(provider, descriptor);
        var proxy = DispatchProxy.Create<IMessageBus, CatalogMessageBusProxy>();
        var typed = (CatalogMessageBusProxy)(object)proxy;
        typed.Initialize(inner, provider.GetRequiredService<IHttpContextAccessor>());
        return proxy;
    }

#pragma warning disable IDE0046 // Early returns keep service registration materialization readable.
    private static IMessageBus CreateInnerBus(IServiceProvider provider, ServiceDescriptor descriptor)
    {
        if (descriptor.ImplementationInstance is IMessageBus instance)
        {
            return instance;
        }

        if (descriptor.ImplementationFactory is { } factory)
        {
            return (IMessageBus)factory(provider);
        }

        return descriptor.ImplementationType is { } type
            ? (IMessageBus)ActivatorUtilities.CreateInstance(provider, type)
            : throw new InvalidOperationException("Orders fixture could not materialize the real IMessageBus registration.");
    }
#pragma warning restore IDE0046

    private bool TryGetPendingMarker(HttpContext http, out DispatchMarker marker)
    {
        marker = null!;
        if (!http.Request.Headers.TryGetValue(RequestHeader, out var values) || values.Count != 1)
        {
            return false;
        }

        lock (_pending)
        {
            if (_pending.TryGetValue(values.ToString(), out var found))
            {
                marker = found;
                return true;
            }

            return false;
        }
    }

    private static bool IsExactStaffCatalogGet(HttpContext http) =>
        string.Equals(http.Request.Method, HttpMethod.Get.Method, StringComparison.OrdinalIgnoreCase)
        && StaffCatalogPath.IsMatch(http.Request.Path.Value ?? string.Empty);

    private sealed class RequestFilter(CommerceCatalogDispatchWitness witness) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            _ = app.Use(async (http, invoke) =>
            {
                if (!witness.TryGetPendingMarker(http, out var marker) || !IsExactStaffCatalogGet(http))
                {
                    await invoke(http).ConfigureAwait(false);
                    return;
                }

                marker.Attach();
                http.Items[MarkerItemKey] = marker;
                try
                {
                    await invoke(http).ConfigureAwait(false);
                }
                finally
                {
                    _ = marker.Completed.TrySetResult();
                }
            });
            next(app);
        };
    }

    /// <summary>One armed request marker and its observed dispatch count.</summary>
    internal sealed class DispatchMarker
    {
        private int _attached;
        private int _dispatches;

        internal bool Attached => Volatile.Read(ref _attached) != 0;

        internal int Dispatches => Volatile.Read(ref _dispatches);

        internal TaskCompletionSource Completed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal void Attach() => Interlocked.Exchange(ref _attached, 1);

        internal void Increment() => Interlocked.Increment(ref _dispatches);
    }

#pragma warning disable CA1852, MA0053 // DispatchProxy requires a non-sealed proxy type with a parameterless constructor.
    private class CatalogMessageBusProxy : DispatchProxy
    {
        private IMessageBus _inner = null!;
        private IHttpContextAccessor _http = null!;

        internal void Initialize(IMessageBus inner, IHttpContextAccessor http)
        {
            _inner = inner;
            _http = http;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod is null || _inner is null)
            {
                throw new InvalidOperationException("The catalog dispatch witness received an invalid message-bus invocation.");
            }

            if (args is not null && Array.Exists(args, static argument => argument is GetAdminCatalogQuery))
            {
                Record(_http.HttpContext);
            }

            try
            {
                return targetMethod.Invoke(_inner, args);
            }
            catch (TargetInvocationException exception) when (exception.InnerException is not null)
            {
                ExceptionDispatchInfo.Capture(exception.InnerException).Throw();
                throw;
            }
        }
    }
#pragma warning restore CA1852, MA0053
}
#pragma warning restore SA1202, SA1204
