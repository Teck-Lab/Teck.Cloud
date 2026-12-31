using ErrorOr;

namespace Teck.Cloud.Commerce.Orders.Domain.Common;

/// <summary>An opaque validated product-family identifier.</summary>
public sealed class ProductFamilyId : IEquatable<ProductFamilyId>
{
    /// <summary>The maximum encoded product-family length.</summary>
    public const int MaxLength = 64;

    private ProductFamilyId(string value)
    {
        Value = value;
    }

    /// <summary>Gets the validated lowercase product-family identifier.</summary>
    public string Value { get; }

    /// <summary>Creates a validated product-family identifier.</summary>
    /// <param name="value">The candidate family.</param>
    /// <returns>The validated family, or a stable validation error.</returns>
    public static ErrorOr<ProductFamilyId> Create(string? value) =>
        IsValid(value)
            ? new ProductFamilyId(value!)
            : Error.Validation("invalid_request", "The product family id must match the opaque family contract.");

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

    /// <inheritdoc/>
    public bool Equals(ProductFamilyId? other) =>
        other is not null && string.Equals(Value, other.Value, StringComparison.Ordinal);

    /// <inheritdoc/>
    public override bool Equals(object? obj) => Equals(obj as ProductFamilyId);

    /// <inheritdoc/>
    public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(Value);

    /// <inheritdoc/>
    public override string ToString() => Value;
}
