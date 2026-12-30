namespace Teck.Cloud.Commerce.Orders.Domain.Common;

/// <summary>Validates opaque product-family identities.</summary>
public static class ProductFamilyIds
{
    /// <summary>The maximum encoded product-family length.</summary>
    public const int MaxLength = 64;

    /// <summary>Checks whether a value matches the frozen opaque family shape.</summary>
    /// <param name="value">The candidate family.</param>
    /// <returns>Whether the value is a lowercase product family identifier.</returns>
    public static bool IsValid(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > MaxLength || value[0] is < 'a' or > 'z')
        {
            return false;
        }

        for (var index = 1; index < value.Length; index++)
        {
            if (value[index] is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-')
            {
                continue;
            }

            return false;
        }

        return true;
    }
}
