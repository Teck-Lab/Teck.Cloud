using FluentValidation;
using SharedKernel.Core.MultiTenancy;

namespace ArchitectureRuleFixtures.Invalid.Application.Sales.Queries;

/// <summary>Negative fixture: an external event validator outside the designated consumer area.</summary>
public sealed class ExternalEventValidator : AbstractValidator<ITenantMessage>
{
    /// <summary>Initializes a new instance of the <see cref="ExternalEventValidator"/> class.</summary>
    public ExternalEventValidator()
    {
        _ = RuleFor(message => message.TenantId).NotEmpty();
    }
}
