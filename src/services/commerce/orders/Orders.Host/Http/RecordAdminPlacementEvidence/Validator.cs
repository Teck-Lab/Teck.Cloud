using FastEndpoints;
using FluentValidation;

namespace Teck.Cloud.Commerce.Orders.Host.Http.RecordAdminPlacementEvidence;

/// <summary>Validates the RecordAdminPlacementEvidence body before dispatch.</summary>
public sealed class RecordAdminPlacementEvidenceValidator : Validator<RecordAdminPlacementEvidenceRequest>
{
    /// <summary>Initializes a new instance of the <see cref="RecordAdminPlacementEvidenceValidator"/> class.</summary>
    public RecordAdminPlacementEvidenceValidator()
    {
        _ = RuleFor(req => req.PlacementId).Must(value => Guid.TryParse(value, out _));
        _ = RuleFor(req => req.EvidenceReference).NotEmpty().Must(value => value?.Trim().Length <= 512);
        _ = RuleFor(req => req.ExpectedRevision).GreaterThan(0U);
    }
}
