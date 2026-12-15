using SharedKernel.Infrastructure.Auth;

namespace Teck.Cloud.Commerce.Contracts;

/// <summary>Obtains the scoped Orders workload token for the internal Licensing entitlement calls.</summary>
/// <param name="tokens">The OAuth client used to request the Licensing workload token.</param>
internal sealed class OrdersWorkloadTokenProvider(OAuthTokenClient tokens) : IAccessTokenProvider
{
    /// <inheritdoc/>
    public async Task<string> GetTokenAsync(string audience, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(audience);
        return !string.Equals(audience, CommerceAuth.LicensingGrpcAudience, StringComparison.Ordinal)
            ? throw new InvalidOperationException("Orders has no commerce credential for the requested audience.")
            : (await tokens.ClientCredentialsAsync(audience, cancellationToken).ConfigureAwait(false)).AccessToken;
    }
}
