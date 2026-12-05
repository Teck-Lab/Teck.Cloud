using System.Net;
using Microsoft.AspNetCore.Http;
using SharedKernel.Infrastructure.Auth;
using Teck.Cloud.Commerce.Contracts;
using Teck.Cloud.Commerce.Gateway.Errors;

namespace Teck.Cloud.Commerce.Gateway.Proxy;

/// <summary>Exchanges the customer bearer while preserving the single validated organization alias.</summary>
/// <param name="tokens">The confidential customer edge OAuth client.</param>
internal sealed class CustomerOrdersHttpTokenExchange(OAuthTokenClient tokens) : IOrdersHttpTokenExchange
{
    /// <inheritdoc/>
    public async ValueTask<OrdersHttpExchangeResult> ExchangeAsync(HttpContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        string subjectToken;
        string organizationAlias;
        try
        {
            subjectToken = CommerceAuth.OriginToken(context);
            organizationAlias = CommerceAuth.SelectedOrganizationAlias(context);
        }
        catch (UnauthorizedAccessException)
        {
            return OrdersHttpExchangeResult.Failure(CommerceProblemFactory.FromCode(CommerceErrorCodes.Unauthenticated));
        }
        catch (InvalidOperationException)
        {
            return OrdersHttpExchangeResult.Failure(CommerceProblemFactory.FromCode(CommerceErrorCodes.Forbidden));
        }

        try
        {
            var exchanged = await tokens
                .ExchangeForOrganizationAsync(CommerceAuth.OrdersHttpAudience, subjectToken, organizationAlias, cancellationToken)
                .ConfigureAwait(false);
            return OrdersHttpExchangeResult.Success(exchanged.AccessToken);
        }
        catch (ArgumentException)
        {
            return OrdersHttpExchangeResult.Failure(CommerceProblemFactory.FromCode(CommerceErrorCodes.Forbidden));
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
