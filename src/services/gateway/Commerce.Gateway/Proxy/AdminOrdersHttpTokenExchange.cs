using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using SharedKernel.Infrastructure.Auth;
using Teck.Cloud.Commerce.Contracts;
using Teck.Cloud.Commerce.Gateway.Errors;

namespace Teck.Cloud.Commerce.Gateway.Proxy;

/// <summary>Exchanges the staff bearer for the Orders HTTP audience without any organization scope.</summary>
/// <param name="tokens">The confidential admin edge OAuth client.</param>
/// <param name="options">The trusted admin realm boundary and edge client identity.</param>
/// <param name="logger">The exchange failure logger; never receives token material.</param>
internal sealed class AdminOrdersHttpTokenExchange(OAuthTokenClient tokens, CommerceAuthOptions options, ILogger<AdminOrdersHttpTokenExchange> logger) : IOrdersHttpTokenExchange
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
            await CommerceAuth.ValidateDelegatedIdentityAsync(
                exchanged.AccessToken,
                context.User,
                context.RequestServices,
                options.AdminBoundary.Issuer.AbsoluteUri,
                CommerceAuth.OrdersHttpAudience,
                options.ClientId ?? CommerceAuth.AdminGatewayClientId,
                requireOrganizationMembership: false,
                requiredResourceRole: null,
                cancellationToken: cancellationToken).ConfigureAwait(false);
            return OrdersHttpExchangeResult.Success(exchanged.AccessToken);
        }
        catch (InvalidOperationException error)
        {
#pragma warning disable CA1848 // One diagnostic log per rejected exchange; no high-volume path.
            logger.LogWarning(error, "Delegated identity continuity validation failed.");
#pragma warning restore CA1848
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
