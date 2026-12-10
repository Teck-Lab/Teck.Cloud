using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Net.Http.Headers;

namespace Teck.Cloud.Commerce.Gateway.Proxy.ApiCatalogue;

/// <summary>Verifies the one configured Basic credential without logging or forwarding it.</summary>
internal sealed class ApiCatalogueBasicAuthentication
{
    private readonly byte[] _expectedUserHash;
    private readonly byte[] _expectedPasswordHash;

    /// <summary>Initializes a new instance of the <see cref="ApiCatalogueBasicAuthentication"/> class.</summary>
    /// <param name="password">The configured non-empty catalogue password.</param>
    public ApiCatalogueBasicAuthentication(string password)
    {
        ArgumentException.ThrowIfNullOrEmpty(password);
        _expectedUserHash = SHA256.HashData(Encoding.UTF8.GetBytes(ApiCatalogueContracts.BasicUser));
        _expectedPasswordHash = SHA256.HashData(Encoding.UTF8.GetBytes(password));
    }

    /// <summary>Checks exactly one well-formed Basic header with constant-time user and password comparison.</summary>
    /// <param name="request">The current catalogue request.</param>
    /// <returns>True only for the exact configured credential.</returns>
    internal bool IsAuthenticated(HttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var values = request.Headers[HeaderNames.Authorization];
        if (values.Count != 1 || values[0] is not { Length: > 0 } header)
        {
            return false;
        }

        var space = header.IndexOf(' ', StringComparison.Ordinal);
        if (space <= 0
            || !header.AsSpan(0, space).Equals("Basic".AsSpan(), StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var parameter = header.AsSpan(space + 1);
        if (parameter.Length == 0)
        {
            return false;
        }

        var buffer = new byte[parameter.Length];
        if (!Convert.TryFromBase64Chars(parameter, buffer, out var written))
        {
            return false;
        }

        var decoded = buffer.AsSpan(0, written);
        var colon = decoded.IndexOf((byte)':');
        if (colon < 0)
        {
            return false;
        }

        var userMatch = CryptographicOperations.FixedTimeEquals(
            SHA256.HashData(decoded[..colon]),
            _expectedUserHash);
        var passwordMatch = CryptographicOperations.FixedTimeEquals(
            SHA256.HashData(decoded[(colon + 1)..]),
            _expectedPasswordHash);
        return userMatch && passwordMatch;
    }
}
