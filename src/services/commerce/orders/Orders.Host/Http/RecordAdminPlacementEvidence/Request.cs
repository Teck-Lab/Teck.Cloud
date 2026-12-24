namespace Teck.Cloud.Commerce.Orders.Host.Http.RecordAdminPlacementEvidence;

/// <summary>JSON body for RecordAdminPlacementEvidence.</summary>
public sealed class RecordAdminPlacementEvidenceRequest
{
    /// <summary>Gets the placement identifier.</summary>
    public required string PlacementId { get; init; }

    /// <summary>Gets the reference to the placement proof.</summary>
    public required string EvidenceReference { get; init; }

    /// <summary>Gets the current order revision.</summary>
    public required uint ExpectedRevision { get; init; }
}
