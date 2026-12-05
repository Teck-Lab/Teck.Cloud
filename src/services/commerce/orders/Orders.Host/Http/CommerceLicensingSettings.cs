using SharedKernel.Infrastructure.Auth;

namespace Teck.Cloud.Commerce.Orders.Host.Http;

/// <summary>Validated private Licensing endpoint and Orders workload credentials.</summary>
public sealed class CommerceLicensingSettings
{
    /// <summary>Gets the Licensing gRPC base address.</summary>
    public required Uri GrpcAddress { get; init; }

    /// <summary>Gets the Orders workload token endpoint.</summary>
    public required Uri TokenEndpoint { get; init; }

    /// <summary>Gets the Orders workload client identifier.</summary>
    public required string ClientId { get; init; }

    /// <summary>Gets the Orders workload client secret.</summary>
    public required string ClientSecret { get; init; }

    /// <summary>Gets the transport trust boundary for the private Licensing calls.</summary>
    public IdentityTransport Transport { get; init; }

    /// <summary>Loads and validates the <c lang="text">CommerceOrders:Licensing</c> and <c lang="text">CommerceOrders:Workload</c> settings.</summary>
    /// <param name="section">The <c lang="text">CommerceOrders</c> configuration section.</param>
    /// <returns>The validated settings.</returns>
    /// <exception cref="InvalidOperationException">A required setting is missing or unsafe.</exception>
    public static CommerceLicensingSettings Load(IConfiguration section)
    {
        ArgumentNullException.ThrowIfNull(section);
        var transport = ParseTransport(section["Workload:Transport"]);
        return new CommerceLicensingSettings
        {
            GrpcAddress = ParseAddress(section["Licensing:GrpcAddress"], "CommerceOrders:Licensing:GrpcAddress", transport),
            TokenEndpoint = ParseAddress(section["Workload:TokenEndpoint"], "CommerceOrders:Workload:TokenEndpoint", transport),
            ClientId = Required(section["Workload:ClientId"], "CommerceOrders:Workload:ClientId"),
            ClientSecret = Required(section["Workload:ClientSecret"], "CommerceOrders:Workload:ClientSecret"),
            Transport = transport,
        };
    }

    /// <inheritdoc/>
    public override string ToString() => "CommerceLicensingSettings { credentials redacted }";

    private static Uri ParseAddress(string? value, string key, IdentityTransport transport) =>
        Uri.TryCreate(value, UriKind.Absolute, out var address)
        && address.UserInfo.Length == 0
        && address.Fragment.Length == 0
        && (string.Equals(address.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal) || transport != IdentityTransport.Https)
            ? address
            : throw new InvalidOperationException(
                key + " must be an absolute HTTPS address, or HTTP only under an explicit protected transport.");

    private static string Required(string? value, string key) =>
        string.IsNullOrWhiteSpace(value)
            ? throw new InvalidOperationException(key + " is required.")
            : value;

    private static IdentityTransport ParseTransport(string? value) =>
        value switch
        {
            _ when string.IsNullOrWhiteSpace(value) => IdentityTransport.Https,
            _ when Enum.TryParse<IdentityTransport>(value, ignoreCase: true, out var transport) && Enum.IsDefined(transport) => transport,
            _ => throw new InvalidOperationException(
                "CommerceOrders:Workload:Transport must be Https, AmbientMesh or IsolatedDevelopment."),
        };
}
