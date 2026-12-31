using ArchitectureRuleFixtures.Valid.Domain.Common;
using FluentValidation;

namespace ArchitectureRuleFixtures.Valid.Application.Sales.EventHandlers.IntegrationEvents;

/// <summary>Validates a shared external event inside the service's integration-event consumer area.</summary>
public sealed class ExternalOrderEventValidator : AbstractValidator<ExternalOrderEvent>
{
    /// <summary>Initializes a new instance of the <see cref="ExternalOrderEventValidator"/> class.</summary>
    public ExternalOrderEventValidator()
    {
        _ = RuleFor(message => message.OrderId).NotEmpty();
    }
}
