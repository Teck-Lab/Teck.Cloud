using Microsoft.AspNetCore.Http;

namespace Teck.Cloud.Commerce.Gateway.Proxy;

/// <summary>Exchanges the validated ingress bearer for one delegated Orders HTTP audience per request.</summary>
internal interface IOrdersHttpTokenExchange
{
    /// <summary>Performs one per-request exchange for the Orders HTTP audience.</summary>
    /// <param name="context">The authenticated ingress request.</param>
    /// <param name="cancellationToken">Request cancellation.</param>
    /// <returns>The delegated token outcome; no token is cached.</returns>
    ValueTask<OrdersHttpExchangeResult> ExchangeAsync(HttpContext context, CancellationToken cancellationToken);
}
