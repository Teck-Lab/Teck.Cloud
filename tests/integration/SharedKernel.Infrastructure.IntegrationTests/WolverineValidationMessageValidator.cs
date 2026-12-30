using FluentValidation;

namespace SharedKernel.Infrastructure.IntegrationTests;

/// <summary>FluentValidation rules applied by Wolverine's message middleware.</summary>
public sealed class WolverineValidationMessageValidator : AbstractValidator<WolverineValidationMessage>
{
    /// <summary>Initializes a new instance of the <see cref="WolverineValidationMessageValidator"/> class.</summary>
    /// <param name="recorder">The host-local invocation recorder.</param>
    public WolverineValidationMessageValidator(WolverineValidationRecorder recorder)
    {
        _ = RuleFor(message => message.Name)
            .Custom((_, _) => recorder.RecordValidation())
            .NotEmpty()
            .WithMessage("Name is required.");
    }
}
