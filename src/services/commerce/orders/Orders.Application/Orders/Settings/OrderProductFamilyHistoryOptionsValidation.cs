using Microsoft.Extensions.Options;
using Teck.Cloud.Commerce.Orders.Application.Orders.Identity;

namespace Teck.Cloud.Commerce.Orders.Application.Orders.Settings;

/// <summary>Validates the explicitly bounded historical provenance map before host startup.</summary>
public sealed class OrderProductFamilyHistoryOptionsValidation : IValidateOptions<OrderProductFamilyHistoryOptions>
{
    /// <inheritdoc/>
    public ValidateOptionsResult Validate(string? name, OrderProductFamilyHistoryOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        try
        {
            OrderProductFamilyHistory.Validate(options);
            return ValidateOptionsResult.Success;
        }
        catch (InvalidOperationException exception)
        {
            return ValidateOptionsResult.Fail(exception.Message);
        }
    }
}
