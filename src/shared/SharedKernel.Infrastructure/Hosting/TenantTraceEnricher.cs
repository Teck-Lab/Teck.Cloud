using System.Diagnostics;
using Serilog.Core;
using Serilog.Events;
using SharedKernel.Infrastructure.Http;

namespace SharedKernel.Infrastructure.Hosting;

internal sealed class TenantTraceEnricher : ILogEventEnricher
{
    public void Enrich(LogEvent logEvent, ILogEventPropertyFactory propertyFactory)
    {
        if (logEvent.Properties.ContainsKey(PublicProblemExceptionHandler.TenantTraceExcludedProperty))
        {
            logEvent.RemovePropertyIfPresent(PublicProblemExceptionHandler.TenantTraceExcludedProperty);
            return;
        }

        if (Activity.Current?.GetTagItem("tenant.id") is string tenant)
        {
            logEvent.AddPropertyIfAbsent(propertyFactory.CreateProperty("TenantId", tenant));
        }
    }
}
