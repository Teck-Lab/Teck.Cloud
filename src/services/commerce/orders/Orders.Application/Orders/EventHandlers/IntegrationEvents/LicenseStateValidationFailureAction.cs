using FluentValidation;
using FluentValidation.Results;
using Teck.Cloud.Commerce.Contracts;
using Wolverine.FluentValidation;

namespace Teck.Cloud.Commerce.Orders.Application.Orders.EventHandlers.IntegrationEvents;

/// <summary>Keeps durable validation diagnostics free of the malformed event payload.</summary>
public sealed class LicenseStateValidationFailureAction : IFailureAction<LicenseStateEvent>
{
    /// <inheritdoc/>
    public void Throw(LicenseStateEvent message, IReadOnlyList<ValidationFailure> failures)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(failures);
        throw new ValidationException("The license-state event is invalid.");
    }
}
