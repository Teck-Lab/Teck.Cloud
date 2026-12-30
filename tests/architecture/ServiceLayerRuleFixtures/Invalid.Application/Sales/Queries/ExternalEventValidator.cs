using ArchitectureRuleFixtures.Valid.Domain.Common;
using FluentValidation;

namespace ArchitectureRuleFixtures.Invalid.Application.Sales.Queries;

/// <summary>Negative fixture: an external integration event validator outside the designated consumer area.</summary>
public sealed class ExternalEventValidator : AbstractValidator<ExternalOrderEvent>
{
    /// <summary>Initializes a new instance of the <see cref="ExternalEventValidator"/> class.</summary>
    public ExternalEventValidator()
    {
        _ = RuleFor(message => message.OrderId).NotEmpty();
    }
}
