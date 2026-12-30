using FluentValidation;

namespace Teck.Cloud.Commerce.Orders.Application.Orders.Features.RecordPlacementEvidence.V1;

/// <summary>Validates placement evidence input before handler work.</summary>
public sealed class RecordPlacementEvidenceCommandValidator : AbstractValidator<RecordPlacementEvidenceCommand>
{
    /// <summary>Initializes a new instance of the <see cref="RecordPlacementEvidenceCommandValidator"/> class.</summary>
    public RecordPlacementEvidenceCommandValidator()
    {
        _ = RuleFor(command => command.PlacementId).Must(value => Guid.TryParse(value, out _));
        _ = RuleFor(command => command.EvidenceReference)
            .NotEmpty()
            .Must(reference => reference is null || reference.Trim().Length <= 512);
        _ = RuleFor(command => command.ExpectedRevision).GreaterThan(0U);
    }
}
