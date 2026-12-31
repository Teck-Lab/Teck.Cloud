using FluentValidation;

namespace ArchitectureRuleFixtures.Valid.Application.Sales.Features.CreateOrder.V1;

/// <summary>Positive fixture: a same-assembly non-command validator stays in its request feature slice.</summary>
public sealed class LocalOrderNoteValidator : AbstractValidator<LocalOrderNote>
{
    /// <summary>Initializes a new instance of the <see cref="LocalOrderNoteValidator"/> class.</summary>
    public LocalOrderNoteValidator()
    {
        _ = RuleFor(note => note.Note).NotEmpty();
    }
}
