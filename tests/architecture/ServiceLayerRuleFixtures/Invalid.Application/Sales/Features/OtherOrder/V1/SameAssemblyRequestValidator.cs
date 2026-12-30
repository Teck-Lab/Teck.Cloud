using FluentValidation;

namespace ArchitectureRuleFixtures.Invalid.Application.Sales.Features.OtherOrder.V1;

/// <summary>Negative fixture: a same-assembly validator deliberately placed in another feature slice.</summary>
public sealed class SameAssemblyRequestValidator : AbstractValidator<ArchitectureRuleFixtures.Invalid.Application.Sales.Features.CreateOrder.V1.SameAssemblyRequest>
{
    /// <summary>Initializes a new instance of the <see cref="SameAssemblyRequestValidator"/> class.</summary>
    public SameAssemblyRequestValidator()
    {
        _ = RuleFor(request => request.Name).NotEmpty();
    }
}
