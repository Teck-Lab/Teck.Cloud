using Microsoft.Extensions.Configuration;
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
    /// <returns>The validated settings.</returns>
    /// <exception cref="InvalidOperationException">The mandatory Orders HTTP address or the transport is missing or unsafe.</exception>
    public static CommerceGatewayOptions Load(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var transport = ParseTransport(configuration["Commerce:Transport"]);
        return new CommerceGatewayOptions
        {
            OrdersHttpAddress = ParseAddress(configuration["Commerce:Orders:HttpAddress"], "Commerce:Orders:HttpAddress", transport),
            Transport = transport,
        };
    }

    private static Uri ParseAddress(string? value, string key, IdentityTransport transport) =>
        Uri.TryCreate(value, UriKind.Absolute, out var address)
            && address.UserInfo.Length == 0
            && address.Fragment.Length == 0
            && (string.Equals(address.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal) || transport != IdentityTransport.Https)
            ? address
            : throw new InvalidOperationException(key + " must be an absolute HTTPS address, or HTTP only under an explicit protected transport.");

    private static IdentityTransport ParseTransport(string? value) =>
        string.IsNullOrWhiteSpace(value) ? IdentityTransport.Https : RequiredTransport(value);

    private static IdentityTransport RequiredTransport(string value) =>
        Enum.TryParse<IdentityTransport>(value, ignoreCase: true, out var transport) && Enum.IsDefined(transport)
            ? transport
            : throw new InvalidOperationException("Commerce:Transport must be Https, AmbientMesh or IsolatedDevelopment.");
}
