namespace Teck.Cloud.Commerce.Licensing.Application.Entitlements.ReadModels;

/// <summary>Verification result: effective claims when valid, or one stable rejection.</summary>
/// <param name="Valid">Whether the document is effective.</param>
/// <param name="Claims">Effective claims; present only when valid.</param>
/// <param name="Rejection">The stable rejection; none when valid.</param>
/// <param name="DesiredRevision">The desired entitlement generation the verified grant targets; zero when rejected.</param>
public sealed record LicenseVerificationView(
    bool Valid,
    LicenseClaimView? Claims,
    LicenseRejection Rejection,
    uint DesiredRevision = 0);
