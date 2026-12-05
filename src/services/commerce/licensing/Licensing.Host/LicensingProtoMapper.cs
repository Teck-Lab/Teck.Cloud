using Google.Protobuf.WellKnownTypes;
using Riok.Mapperly.Abstractions;
using Teck.Cloud.Commerce.Licensing.Application.Entitlements.Features.GetCurrentLicense.V1;
using Teck.Cloud.Commerce.Licensing.Application.Entitlements.Features.VerifyLicense.V1;
using Teck.Cloud.Commerce.Licensing.Application.Entitlements.ReadModels;
using Teck.Cloud.Commerce.Licensing.Domain.Aggregates.LicenseGrants;

namespace Teck.Cloud.Commerce.Licensing.Host;

/// <summary>Generated structural mappings between Licensing Application contracts and the frozen protobuf messages.</summary>
[Mapper(
    AutoUserMappings = false,
    AllowNullPropertyAssignment = false,
    PropertyNameMappingStrategy = PropertyNameMappingStrategy.CaseInsensitive,
    RequiredMappingStrategy = RequiredMappingStrategy.Target)]
internal static partial class LicensingProtoMapper
{
    /// <summary>Maps a validated lookup to its Application query.</summary>
    /// <param name="request">The wire request.</param>
    /// <param name="tenantId">The validated organization.</param>
    /// <param name="orderId">The parsed order UUID.</param>
    /// <param name="subscriptionId">The parsed subscription UUID.</param>
    /// <returns>The Application query.</returns>
    internal static partial GetCurrentLicenseQuery ToQuery(V1.GetCurrentLicenseRequest request, string tenantId, Guid orderId, Guid subscriptionId);

    /// <summary>Maps a verification request with its validated tenant binding.</summary>
    /// <param name="request">The wire request.</param>
    /// <param name="tenantId">The validated caller organization.</param>
    /// <param name="expectedTenantId">The validated organization binding, not the raw wire value.</param>
    /// <returns>The Application query.</returns>
    [MapperIgnoreSource(nameof(V1.VerifyLicenseRequest.ExpectedTenantId))]
    internal static partial VerifyLicenseQuery ToQuery(V1.VerifyLicenseRequest request, string tenantId, string expectedTenantId);

    /// <summary>Maps the current license envelope result to its wire response.</summary>
    /// <param name="value">The application envelope.</param>
    /// <returns>The wire response.</returns>
    [MapPropertyFromSource(nameof(V1.GetCurrentLicenseResponse.License))]
    internal static partial V1.GetCurrentLicenseResponse ToResponse(LicenseEnvelopeView value);

    /// <summary>Maps the verification result to its wire response, preserving absent claims.</summary>
    /// <param name="value">The application verification result.</param>
    /// <returns>The wire response.</returns>
    [MapProperty(nameof(LicenseVerificationView.Rejection), nameof(V1.VerifyLicenseResponse.Rejection), Use = nameof(ToWireRejection))]
    internal static partial V1.VerifyLicenseResponse ToResponse(LicenseVerificationView value);

    /// <summary>Maps one license envelope to the wire contract.</summary>
    /// <param name="value">The application envelope.</param>
    /// <returns>The wire envelope.</returns>
    [MapProperty(nameof(LicenseEnvelopeView.ExpiresAt), nameof(V1.LicenseEnvelope.ExpiresAt), Use = nameof(ToWireTimestamp))]
    internal static partial V1.LicenseEnvelope ToLicenseEnvelope(LicenseEnvelopeView value);

    /// <summary>Maps verified claims to the wire contract.</summary>
    /// <param name="value">The application claims.</param>
    /// <returns>The wire claims.</returns>
    [MapProperty(nameof(LicenseClaimView.OrderId), nameof(V1.LicenseClaims.OrderId), Use = nameof(ToWireId))]
    [MapProperty(nameof(LicenseClaimView.SubscriptionId), nameof(V1.LicenseClaims.SubscriptionId), Use = nameof(ToWireId))]
    [MapProperty(nameof(LicenseClaimView.Tier), nameof(V1.LicenseClaims.Tier), Use = nameof(ToWireTier))]
    [MapProperty(nameof(LicenseClaimView.ExpiresAt), nameof(V1.LicenseClaims.ExpiresAt), Use = nameof(ToWireTimestamp))]
    internal static partial V1.LicenseClaims ToClaims(LicenseClaimView value);

    private static string ToWireId(Guid id) => id.ToString("D");

    private static Timestamp ToWireTimestamp(DateTimeOffset value) => Timestamp.FromDateTimeOffset(value);

    private static V1.Tier ToWireTier(LicenseTier tier) => tier switch
    {
        LicenseTier.Shared => V1.Tier.Shared,
        LicenseTier.Dedicated => V1.Tier.Dedicated,
        _ => V1.Tier.Unspecified,
    };

    private static V1.RejectionCode ToWireRejection(LicenseRejection rejection) => rejection switch
    {
        LicenseRejection.None => V1.RejectionCode.Unspecified,
        LicenseRejection.InvalidSignature => V1.RejectionCode.InvalidSignature,
        LicenseRejection.Expired => V1.RejectionCode.Expired,
        LicenseRejection.Revoked => V1.RejectionCode.Revoked,
        LicenseRejection.WrongBinding => V1.RejectionCode.WrongBinding,
        LicenseRejection.UnknownKey => V1.RejectionCode.UnknownKey,
        _ => V1.RejectionCode.Unspecified,
    };
}
