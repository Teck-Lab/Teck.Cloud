using System.Security.Cryptography;
using System.Text;

namespace Teck.Cloud.Commerce.Orders.Application.Orders.Ports;

/// <summary>The last returned organization position for a name search continuation.</summary>
/// <param name="TenantId">The canonical tenant UUID of the last returned organization.</param>
/// <param name="DisplayNameHash">The lowercase SHA-256 fingerprint of the last returned display name when the cursor was issued.</param>
public sealed record StaffSearchCursorPosition(string TenantId, string DisplayNameHash)
{
    /// <summary>Computes the bounded display-name fingerprint that binds a search continuation to its original sort position.</summary>
    /// <param name="displayName">The trimmed organization display name.</param>
    /// <returns>The lowercase SHA-256 hexadecimal digest.</returns>
    public static string HashDisplayName(string displayName)
    {
        ArgumentNullException.ThrowIfNull(displayName);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(displayName))).ToLowerInvariant();
    }
}
