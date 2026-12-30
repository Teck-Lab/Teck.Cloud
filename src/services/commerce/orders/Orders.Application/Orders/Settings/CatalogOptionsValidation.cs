using Microsoft.Extensions.Options;
using Teck.Cloud.Commerce.Orders.Application.Catalog;

namespace Teck.Cloud.Commerce.Orders.Application.Orders.Settings;

/// <summary>Validates the configured Orders catalog before host startup.</summary>
public sealed class CatalogOptionsValidation : IValidateOptions<CatalogOptions>
{
    /// <inheritdoc/>
    public ValidateOptionsResult Validate(string? name, CatalogOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        try
        {
            CatalogSnapshot.Validate(options);
            return ValidateOptionsResult.Success;
        }
        catch (InvalidOperationException exception)
        {
            return ValidateOptionsResult.Fail(exception.Message);
        }
    }
}
