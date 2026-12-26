using Google.Protobuf.WellKnownTypes;
using Riok.Mapperly.Abstractions;
using Teck.Cloud.Commerce.Licensing.Application.Entitlements.Features.GetCurrentLicense.V1;
using Teck.Cloud.Commerce.Licensing.Application.Entitlements.Features.VerifyLicense.V1;
using Teck.Cloud.Commerce.Licensing.Application.Entitlements.ReadModels;
using Teck.Cloud.Commerce.Licensing.Domain.Aggregates.LicenseGrants;

namespace Teck.Cloud.Commerce.Licensing.Host.Grpc;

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
    internal static partial GetCurrentLicenseQuery ToQuery(V2.GetCurrentLicenseRequest request, string tenantId, Guid orderId, Guid subscriptionId);

    /// <summary>Maps a verification request with its validated tenant binding.</summary>
    /// <param name="request">The wire request.</param>
    /// <param name="tenantId">The validated caller organization.</param>
    /// <param name="expectedTenantId">The validated organization binding, not the raw wire value.</param>
    /// <returns>The Application query.</returns>
    [MapperIgnoreSource(nameof(V2.VerifyLicenseRequest.ExpectedTenantId))]
    internal static partial VerifyLicenseQuery ToQuery(V2.VerifyLicenseRequest request, string tenantId, string expectedTenantId);

    /// <summary>Maps the current license envelope result to its wire response.</summary>
    /// <param name="value">The application envelope.</param>
    /// <returns>The wire response.</returns>
    [MapPropertyFromSource(nameof(V2.GetCurrentLicenseResponse.License))]
    internal static partial V2.GetCurrentLicenseResponse ToResponse(LicenseEnvelopeView value);

    /// <summary>Maps the verification result to its wire response, preserving absent claims.</summary>
    /// <param name="value">The application verification result.</param>
    /// <returns>The wire response.</returns>
    [MapProperty(nameof(LicenseVerificationView.Rejection), nameof(V2.VerifyLicenseResponse.Rejection), Use = nameof(ToWireRejection))]
    internal static partial V2.VerifyLicenseResponse ToResponse(LicenseVerificationView value);

    /// <summary>Maps one license envelope to the wire contract.</summary>
    /// <param name="value">The application envelope.</param>
    /// <returns>The wire envelope.</returns>
    [MapProperty(nameof(LicenseEnvelopeView.ExpiresAt), nameof(V2.LicenseEnvelope.ExpiresAt), Use = nameof(ToWireTimestamp))]
    internal static partial V2.LicenseEnvelope ToLicenseEnvelope(LicenseEnvelopeView value);

    /// <summary>Maps verified claims to the wire contract.</summary>
    /// <param name="value">The application claims.</param>
    /// <returns>The wire claims.</returns>
    [MapProperty(nameof(LicenseClaimView.OrderId), nameof(V2.LicenseClaims.OrderId), Use = nameof(ToWireId))]
    [MapProperty(nameof(LicenseClaimView.SubscriptionId), nameof(V2.LicenseClaims.SubscriptionId), Use = nameof(ToWireId))]
    [MapProperty(nameof(LicenseClaimView.Tier), nameof(V2.LicenseClaims.Tier), Use = nameof(ToWireTier))]
    [MapProperty(nameof(LicenseClaimView.ExpiresAt), nameof(V2.LicenseClaims.ExpiresAt), Use = nameof(ToWireTimestamp))]
    internal static partial V2.LicenseClaims ToClaims(LicenseClaimView value);

    private static string ToWireId(Guid id) => id.ToString("D");

    private static Timestamp ToWireTimestamp(DateTimeOffset value) => Timestamp.FromDateTimeOffset(value);

    private static V2.Tier ToWireTier(LicenseTier tier) => tier switch
    {
        LicenseTier.Shared => V2.Tier.Shared,
        LicenseTier.Dedicated => V2.Tier.Dedicated,
        _ => V2.Tier.Unspecified,
    };

    private static V2.RejectionCode ToWireRejection(LicenseRejection rejection) => rejection switch
    {
        LicenseRejection.None => V2.RejectionCode.Unspecified,
        LicenseRejection.InvalidSignature => V2.RejectionCode.InvalidSignature,
        LicenseRejection.Expired => V2.RejectionCode.Expired,
        LicenseRejection.Revoked => V2.RejectionCode.Revoked,
        LicenseRejection.WrongBinding => V2.RejectionCode.WrongBinding,
        LicenseRejection.UnknownKey => V2.RejectionCode.UnknownKey,
        _ => V2.RejectionCode.Unspecified,
    };
}
