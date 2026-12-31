using FluentValidation;

namespace Teck.Cloud.Commerce.Orders.Application.Orders.Features.DecideOrder.V1;

/// <summary>Validates the decision, reason and revision together before handler work.</summary>
public sealed class DecideOrderCommandValidator : AbstractValidator<DecideOrderCommand>
{
    /// <summary>Initializes a new instance of the <see cref="DecideOrderCommandValidator"/> class.</summary>
    public DecideOrderCommandValidator()
    {
        _ = RuleFor(command => command.Decision).IsInEnum();
        _ = RuleFor(command => command.Reason)
            .NotEmpty()
            .Must(reason => reason is null || reason.Trim().Length <= 512);
        _ = RuleFor(command => command.ExpectedRevision).GreaterThan(0U);
    }
}
