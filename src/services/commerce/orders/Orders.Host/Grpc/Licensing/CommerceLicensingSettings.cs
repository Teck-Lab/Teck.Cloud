using System.Net;
using SharedKernel.Infrastructure.Auth;

namespace Teck.Cloud.Commerce.Orders.Host.Grpc.Licensing;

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
    /// <param name="environment">The hosting environment for the isolated loopback exception.</param>
    /// <returns>The validated settings.</returns>
    /// <exception cref="InvalidOperationException">A required setting is missing or unsafe.</exception>
    public static CommerceLicensingSettings Load(IConfiguration section, IHostEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(section);
        ArgumentNullException.ThrowIfNull(environment);
        var transport = ParseTransport(section["Workload:Transport"]);
        return new CommerceLicensingSettings
        {
            GrpcAddress = ParseAddress(section["Licensing:GrpcAddress"], "CommerceOrders:Licensing:GrpcAddress", transport, environment, allowAmbientCleartext: false),
            TokenEndpoint = ParseAddress(section["Workload:TokenEndpoint"], "CommerceOrders:Workload:TokenEndpoint", transport, environment, allowAmbientCleartext: true),
            ClientId = Required(section["Workload:ClientId"], "CommerceOrders:Workload:ClientId"),
            ClientSecret = Required(section["Workload:ClientSecret"], "CommerceOrders:Workload:ClientSecret"),
            Transport = transport,
        };
    }

    /// <inheritdoc/>
    public override string ToString() => "CommerceLicensingSettings { credentials redacted }";

    private static Uri ParseAddress(
        string? value,
        string key,
        IdentityTransport transport,
        IHostEnvironment environment,
        bool allowAmbientCleartext)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var address)
            || address.UserInfo.Length != 0
            || address.Query.Length != 0
            || address.Fragment.Length != 0)
        {
            throw new InvalidOperationException(key + " must be an absolute URI without user info, query or fragment.");
        }

        var cleartext = string.Equals(address.Scheme, Uri.UriSchemeHttp, StringComparison.Ordinal);
        var permitted = string.Equals(address.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal)
            || (cleartext && allowAmbientCleartext && transport == IdentityTransport.AmbientMesh)
            || (cleartext
                && transport == IdentityTransport.IsolatedDevelopment
                && (string.Equals(environment.EnvironmentName, "Testing", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(environment.EnvironmentName, Environments.Development, StringComparison.OrdinalIgnoreCase))
                && !address.IsDefaultPort
                && IPAddress.TryParse(address.Host, out var parsed)
                && IPAddress.IsLoopback(parsed));
        return permitted
            ? address
            : throw new InvalidOperationException(
                key + " must use HTTPS, or cleartext only as an explicit literal loopback port under IsolatedDevelopment in Testing or Development.");
    }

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
