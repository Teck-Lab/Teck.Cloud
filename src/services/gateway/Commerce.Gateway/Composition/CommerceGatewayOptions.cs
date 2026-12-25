using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using SharedKernel.Infrastructure.Auth;

namespace Teck.Cloud.Commerce.Gateway.Composition;

/// <summary>Trusted Orders HTTP endpoint used by both public commerce edge processes.</summary>
public sealed class CommerceGatewayOptions
{
    /// <summary>Gets the Orders HTTP origin that owns every public operation; mandatory in every environment.</summary>
    public required Uri OrdersHttpAddress { get; init; }

    /// <summary>Gets the transport trust boundary for the edge-to-Orders HTTP hop.</summary>
    public IdentityTransport Transport { get; init; }

    /// <summary>Loads and validates the documented <c lang="text">Commerce</c> settings.</summary>
    /// <param name="configuration">Host configuration.</param>
    /// <param name="environment">Host environment; isolated loopback cleartext is permitted only in Testing or Development.</param>
    /// <returns>The validated settings.</returns>
    /// <exception cref="InvalidOperationException">
    /// The mandatory Orders HTTP address, the transport or the environment/transport combination is missing or unsafe.
    /// </exception>
    public static CommerceGatewayOptions Load(IConfiguration configuration, IHostEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(environment);
        var environmentName = environment.EnvironmentName;
        var transport = ParseTransport(configuration["Commerce:ServiceTransport"] ?? configuration["Commerce:Transport"]);
        return transport == IdentityTransport.IsolatedDevelopment && !IsTestingOrDevelopment(environmentName)
            ? throw new InvalidOperationException(
                "Commerce:ServiceTransport may select IsolatedDevelopment only in Testing or Development.")
            : new CommerceGatewayOptions
            {
                OrdersHttpAddress = ParseAddress(
                    configuration["Commerce:Orders:HttpAddress"],
                    "Commerce:Orders:HttpAddress",
                    transport,
                    environmentName),
                Transport = transport,
            };
    }

    private static Uri ParseAddress(string? value, string key, IdentityTransport transport, string environmentName) =>
        Uri.TryCreate(value, UriKind.Absolute, out var address)
            && IsHttpScheme(address.Scheme)
            && address.UserInfo.Length == 0
            && address.Query.Length == 0
            && address.Fragment.Length == 0
            && IsRootPath(address.AbsolutePath)
            && address.Port is > 0 and <= 65_535
            && (string.Equals(address.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal)
                || (transport == IdentityTransport.IsolatedDevelopment
                    && IsTestingOrDevelopment(environmentName)
                    && HasExplicitPort(value)
                    && IsLiteralLoopback(address.Host)))
            ? address
            : throw InvalidAddress(key);

    private static InvalidOperationException InvalidAddress(string key) =>
        new(key + " must be an absolute HTTPS origin, or cleartext only as a literal 127.0.0.1 or ::1"
            + " address with an explicit port under IsolatedDevelopment in Testing or Development.");

    private static bool HasExplicitPort(string? value)
    {
        var text = value ?? string.Empty;
        var schemeSeparator = text.IndexOf("://", StringComparison.Ordinal);
        if (schemeSeparator < 0)
        {
            return false;
        }

        var authorityStart = schemeSeparator + 3;
        var authorityEnd = text.IndexOfAny(['/', '?', '#'], authorityStart);
        var authority = authorityEnd < 0 ? text[authorityStart..] : text[authorityStart..authorityEnd];
        if (authority.StartsWith('[', StringComparison.Ordinal))
        {
            var closingBracket = authority.IndexOf(']', StringComparison.Ordinal);
            return closingBracket > 0
                && closingBracket + 1 < authority.Length
                && authority[closingBracket + 1] == ':'
                && authority.Length > closingBracket + 2
                && authority[(closingBracket + 2)..].All(char.IsAsciiDigit);
        }

        var portSeparator = authority.LastIndexOf(':', StringComparison.Ordinal);
        return portSeparator > 0
            && authority.Length > portSeparator + 1
            && authority[(portSeparator + 1)..].All(char.IsAsciiDigit);
    }

    private static bool IsLiteralLoopback(string host) =>
        string.Equals(host, "127.0.0.1", StringComparison.Ordinal)
        || string.Equals(host, "::1", StringComparison.Ordinal)
        || string.Equals(host, "[::1]", StringComparison.Ordinal);

    private static bool IsTestingOrDevelopment(string environmentName) =>
        string.Equals(environmentName, "Testing", StringComparison.OrdinalIgnoreCase)
        || string.Equals(environmentName, Environments.Development, StringComparison.OrdinalIgnoreCase);

    private static bool IsHttpScheme(string scheme) =>
        string.Equals(scheme, Uri.UriSchemeHttps, StringComparison.Ordinal)
        || string.Equals(scheme, Uri.UriSchemeHttp, StringComparison.Ordinal);

    private static bool IsRootPath(string path) =>
        path.Length == 0 || string.Equals(path, "/", StringComparison.Ordinal);

    private static IdentityTransport ParseTransport(string? value) =>
        string.IsNullOrWhiteSpace(value) ? IdentityTransport.Https : RequiredTransport(value);

    private static IdentityTransport RequiredTransport(string value) =>
        Enum.TryParse<IdentityTransport>(value, ignoreCase: true, out var transport) && Enum.IsDefined(transport)
            ? transport
            : throw new InvalidOperationException("Commerce:ServiceTransport must be Https, AmbientMesh or IsolatedDevelopment.");
}
