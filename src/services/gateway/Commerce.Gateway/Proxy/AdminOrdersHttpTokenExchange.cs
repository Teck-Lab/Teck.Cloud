using System.Net;
using Microsoft.AspNetCore.Http;
using SharedKernel.Infrastructure.Auth;
using Teck.Cloud.Commerce.Contracts;
using Teck.Cloud.Commerce.Gateway.Errors;

namespace Teck.Cloud.Commerce.Gateway.Proxy;

/// <summary>Exchanges the staff bearer for the Orders HTTP audience without any organization scope.</summary>
/// <param name="tokens">The confidential admin edge OAuth client.</param>
internal sealed class AdminOrdersHttpTokenExchange(OAuthTokenClient tokens) : IOrdersHttpTokenExchange
{
    /// <inheritdoc/>
    public async ValueTask<OrdersHttpExchangeResult> ExchangeAsync(HttpContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        string subjectToken;
        try
        {
            subjectToken = CommerceAuth.OriginToken(context);
        }
        catch (UnauthorizedAccessException)
        {
            return OrdersHttpExchangeResult.Failure(CommerceProblemFactory.FromCode(CommerceErrorCodes.Unauthenticated));
        }

        try
        {
            var exchanged = await tokens
                .ExchangeAsync(CommerceAuth.OrdersHttpAudience, subjectToken, cancellationToken)
                .ConfigureAwait(false);
            return OrdersHttpExchangeResult.Success(exchanged.AccessToken);
        }
        catch (HttpRequestException error) when (error.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Forbidden)
        {
            return OrdersHttpExchangeResult.Failure(CommerceProblemFactory.FromCode(CommerceErrorCodes.Forbidden));
        }
        catch (Exception error) when (error is not OperationCanceledException || !context.RequestAborted.IsCancellationRequested)
        {
            return OrdersHttpExchangeResult.Failure(CommerceProblemFactory.DependencyUnavailable());
        }
    }
}
