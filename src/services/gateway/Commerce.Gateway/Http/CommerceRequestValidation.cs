namespace Teck.Cloud.Commerce.Gateway.Http;

/// <summary>Strict parsing for the small allowlisted commerce edge surface.</summary>
public static class CommerceRequestValidation
{
    /// <summary>Validates a canonical lowercase UUID route value.</summary>
    /// <param name="value">The raw value.</param>
    /// <param name="id">The parsed identifier.</param>
    /// <returns>True only for the exact published pattern.</returns>
    public static bool TryUuid(string? value, out Guid id) =>
        Guid.TryParseExact(value, "D", out id) && string.Equals(value, id.ToString("D"), StringComparison.Ordinal);
}
