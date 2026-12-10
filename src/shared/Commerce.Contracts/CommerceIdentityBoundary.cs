namespace Teck.Cloud.Commerce.Contracts;

/// <summary>One realm's backchannel, realm name and exact public issuer.</summary>
/// <param name="ServerUrl">The trusted Keycloak server URL used for metadata.</param>
/// <param name="Realm">The fixed realm name.</param>
/// <param name="Issuer">The exact issuer compared with every token's <c lang="text">iss</c>.</param>
public sealed record CommerceIdentityBoundary(Uri ServerUrl, string Realm, Uri Issuer)
{
    /// <summary>Derives the conventional Keycloak realm issuer from a server and realm.</summary>
    /// <param name="serverUrl">The trusted Keycloak server URL.</param>
    /// <param name="realm">The fixed realm name.</param>
    /// <returns>The realm URL used as the issuer.</returns>
    public static Uri DeriveIssuer(Uri serverUrl, string realm) => new(
        serverUrl.AbsoluteUri.TrimEnd('/') + "/realms/" + Uri.EscapeDataString(realm));
}
