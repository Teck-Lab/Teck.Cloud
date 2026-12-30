using ArchitectureRuleFixtures.Valid.Domain.Common;
using FluentValidation;

namespace ArchitectureRuleFixtures.Invalid.Application.Sales.EventHandlers.IntegrationEvents;

/// <summary>Negative fixture: a validator in the consumer area targets a foreign non-integration-event type.</summary>
public sealed class ForeignNonEventValidator : AbstractValidator<ExternalOrderNote>
{
    /// <summary>Initializes a new instance of the <see cref="ForeignNonEventValidator"/> class.</summary>
    public ForeignNonEventValidator()
    {
        _ = RuleFor(message => message.OrderId).NotEmpty();
    }
}
