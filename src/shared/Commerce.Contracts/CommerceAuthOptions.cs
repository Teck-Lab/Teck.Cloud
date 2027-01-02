using SharedKernel.Infrastructure.Auth;

namespace Teck.Cloud.Commerce.Contracts;

/// <summary>Trusted commerce identity endpoints and this host's OAuth client.</summary>
/// <remarks>
/// Bind with <see cref="CommerceAuth.FromConfiguration"/> from
/// <c lang="text">Commerce:Identity:ServerUrl</c> (required), <c lang="text">Realm</c> (required), <c lang="text">PublicIssuer</c>,
/// <c lang="text">Transport</c> (<c lang="csharp">Https</c>, <c lang="csharp">AmbientMesh</c> or <c lang="csharp">IsolatedDevelopment</c>),
/// <c lang="text">TokenEndpoint</c>, <c lang="text">ClientId</c>, <c lang="text">ClientSecret</c> and the internal
/// <c lang="text">InternalClientIds:*</c> allowlist. Outbound hosts must supply the token endpoint and confidential client;
/// the tenant directory remains host-owned composition.
/// </remarks>
public sealed class CommerceAuthOptions
{
    /// <summary>The settings section read by <see cref="CommerceAuth.FromConfiguration"/>.</summary>
    public const string ConfigurationSection = "Commerce:Identity";

    /// <summary>Gets the production commerce topology's internal client ids.</summary>
    public static IReadOnlyList<string> DefaultInternalClientIds { get; } = Array.AsReadOnly<string>(
    [
        CommerceAuth.CustomerGatewayClientId,
        CommerceAuth.AdminGatewayClientId,
        CommerceAuth.LicensingClientId,
        CommerceAuth.OrdersWorkloadClientId,
        CommerceAuth.LicensingWorkloadClientId,
    ]);

    /// <summary>Gets the trusted Keycloak server URL, including any path prefix.</summary>
    public required Uri ServerUrl { get; init; }

    /// <summary>Gets the fixed realm name.</summary>
    public required string Realm { get; init; }

    /// <summary>Gets the canonical public issuer, required when the backchannel uses ambient HTTP.</summary>
    public Uri? PublicIssuer { get; init; }

    /// <summary>Gets the explicit transport trust boundary.</summary>
    public IdentityTransport Transport { get; init; }

    /// <summary>Gets a value indicating whether the local, isolated Aspire staff realm uses password-only login.</summary>
    public bool LocalPasswordSignIn { get; init; }

    /// <summary>Gets a value indicating whether this host is an isolated private preview where password-only staff login is allowed outside loopback.</summary>
    public bool IsolatedPreview { get; init; }

    /// <summary>Gets a value indicating whether the gateway accepts its dedicated public PKCE client.</summary>
    public bool EnableScalarClient { get; init; }

    /// <summary>Gets the customer realm's backchannel server URL; defaults to <see cref="ServerUrl"/>.</summary>
    public Uri? CustomerServerUrl { get; init; }

    /// <summary>Gets the customer realm name; defaults to <see cref="Realm"/>.</summary>
    public string? CustomerRealm { get; init; }

    /// <summary>Gets the customer realm's canonical issuer; defaults to the single configured issuer.</summary>
    public Uri? CustomerIssuer { get; init; }

    /// <summary>Gets the admin realm's backchannel server URL; defaults to <see cref="ServerUrl"/>.</summary>
    public Uri? AdminServerUrl { get; init; }

    /// <summary>Gets the admin realm name; defaults to <see cref="Realm"/>.</summary>
    public string? AdminRealm { get; init; }

    /// <summary>Gets the admin realm's canonical issuer; defaults to the single configured issuer.</summary>
    public Uri? AdminIssuer { get; init; }

    /// <summary>Gets this host's OAuth token endpoint, required only when it delegates or exchanges.</summary>
    public Uri? TokenEndpoint { get; init; }

    /// <summary>Gets this host's confidential OAuth client identifier, required only for outbound credentials.</summary>
    public string? ClientId { get; init; }

    /// <summary>Gets this host's secret-supplied OAuth client secret, required only for outbound credentials.</summary>
    public string? ClientSecret { get; init; }

    /// <summary>Gets the exact internal client IDs allowed to present internal RPC roles and tenant metadata.</summary>
    /// <remarks>
    /// Every internal caller must present one matching <c lang="text">azp</c> claim. The default is the production
    /// commerce topology; override it from <c lang="text">Commerce:Identity:InternalClientIds</c> when the realm
    /// uses different client names. An empty or malformed list fails host composition instead of widening access.
    /// </remarks>
    public IReadOnlyList<string> InternalClientIds { get; init; } = DefaultInternalClientIds;

    /// <summary>Gets the customer realm's issuer-bound authentication and metadata boundary.</summary>
    public CommerceIdentityBoundary CustomerBoundary => Boundary(CustomerServerUrl, CustomerRealm, CustomerIssuer);

    /// <summary>Gets the admin realm's issuer-bound authentication and metadata boundary.</summary>
    public CommerceIdentityBoundary AdminBoundary => Boundary(AdminServerUrl, AdminRealm, AdminIssuer);

    /// <inheritdoc/>
    public override string ToString() => "CommerceAuthOptions { credentials redacted }";

    private CommerceIdentityBoundary Boundary(Uri? serverUrl, string? realm, Uri? issuer)
    {
        var resolvedServer = serverUrl ?? ServerUrl;
        var resolvedRealm = string.IsNullOrWhiteSpace(realm) ? Realm : realm;
        return new CommerceIdentityBoundary(
            resolvedServer,
            resolvedRealm,
            issuer ?? PublicIssuer ?? CommerceIdentityBoundary.DeriveIssuer(resolvedServer, resolvedRealm));
    }
}
