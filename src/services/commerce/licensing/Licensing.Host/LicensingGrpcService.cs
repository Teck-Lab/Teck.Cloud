using System.Globalization;
using System.Text.Json;
using ErrorOr;
using Grpc.Core;
using Keycloak.AuthServices.Common.Claims;
using Microsoft.AspNetCore.Authorization;
using SharedKernel.Core.MultiTenancy;
using Teck.Cloud.Commerce.Contracts;
using Teck.Cloud.Commerce.Licensing.Application.Entitlements.ReadModels;
using Teck.Cloud.Commerce.Licensing.V2;
using Wolverine;
using LicensingService = Teck.Cloud.Commerce.Licensing.V2.Licensing;

namespace Teck.Cloud.Commerce.Licensing.Host;

/// <summary>The only private v2 Licensing RPCs; the scoped Orders workload alone is authorized.</summary>
/// <param name="bus">Wolverine request/response dispatch.</param>
/// <param name="operation">The tenant scope established by the shared Commerce interceptor.</param>
public sealed class LicensingGrpcService(IMessageBus bus, OperationContext operation) : LicensingService.LicensingBase
{
    /// <inheritdoc/>
    [Authorize(Policy = CommerceAuth.LicenseReadPolicy)]
    public override Task<GetCurrentLicenseResponse> GetCurrentLicense(GetCurrentLicenseRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        return GetCurrentLicenseAsync(request, context);
    }

    /// <inheritdoc/>
    [Authorize(Policy = CommerceAuth.LicenseVerifyPolicy)]
    public override Task<VerifyLicenseResponse> VerifyLicense(VerifyLicenseRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        return VerifyLicenseAsync(request, context);
    }

    private static Guid RequireUuid(string value) =>
        Guid.TryParseExact(value, "D", out var parsed)
            ? parsed
            : throw CommerceRpc.Error(CommerceErrorCodes.InvalidRequest);

    private static void RequireBindingUuid(ServerCallContext context, string key, Guid expected) =>
        _ = Guid.TryParseExact(CommerceAuth.RequireBindingMetadata(context, key), "D", out var bound) && bound == expected
            ? true
            : throw CommerceRpc.Error(CommerceErrorCodes.InvalidRequest);

    private static Guid? OptionalBindingUuid(ServerCallContext context, string key)
    {
        var value = CommerceAuth.OptionalBindingMetadata(context, key);
        return value is null ? null : ParseUuid(value);
    }

    private static Guid ParseUuid(string value) =>
        Guid.TryParseExact(value, "D", out var parsed)
            ? parsed
            : throw CommerceRpc.Error(CommerceErrorCodes.InvalidRequest);

    private static void RequireBindingRevision(ServerCallContext context, string key, uint expected) =>
        _ = ParseRevision(CommerceAuth.RequireBindingMetadata(context, key)) == expected
            ? true
            : throw CommerceRpc.Error(CommerceErrorCodes.InvalidRequest);

    private static uint? OptionalBindingRevision(ServerCallContext context, string key)
    {
        var value = CommerceAuth.OptionalBindingMetadata(context, key);
        return value is null ? null : ParseRevision(value);
    }

    private static uint ParseRevision(string value) =>
        uint.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)
            && string.Equals(parsed.ToString(CultureInfo.InvariantCulture), value, StringComparison.Ordinal)
            ? parsed
            : throw CommerceRpc.Error(CommerceErrorCodes.InvalidRequest);

    private static RpcException Failure(List<Error> errors)
    {
        var code = errors.Count == 0 ? CommerceErrorCodes.DependencyUnavailable : errors[0].Code;
        return code switch
        {
            CommerceErrorCodes.InvalidRequest => CommerceRpc.Error(CommerceErrorCodes.InvalidRequest),
            CommerceErrorCodes.NotFound => CommerceRpc.Error(CommerceErrorCodes.NotFound),
            CommerceErrorCodes.Forbidden => CommerceRpc.Error(CommerceErrorCodes.Forbidden),
            _ => CommerceRpc.Error(CommerceErrorCodes.DependencyUnavailable),
        };
    }

    private static async Task<RpcException> FailureAsync(List<Error> errors, ServerCallContext context)
    {
        var failure = Failure(errors);
        if (failure.StatusCode == StatusCode.Unavailable)
        {
            // Committing response headers first prevents a trailers-only response; otherwise
            // Grpc.Net.Client surfaces the HTTP headers as trailers alongside the error code.
            await context.WriteResponseHeadersAsync([]).ConfigureAwait(false);
        }

        return failure;
    }

    private static bool HasMismatchedOrganization(ServerCallContext context, string tenantId)
    {
        try
        {
            var organizations = context.GetHttpContext().User.GetOrganizations();
            return organizations.Count > 0
                && (organizations.Count != 1 || !string.Equals(organizations[0].Id, tenantId, StringComparison.Ordinal));
        }
        catch (JsonException)
        {
            return true;
        }
    }

    private static VerifyLicenseResponse VerifiedResponse(
        LicenseVerificationView value,
        Guid? echoedOrderId,
        uint? echoedRevision)
    {
        var response = LicensingProtoMapper.ToResponse(value);
        if (!response.Valid || response.Claims is not { } claims)
        {
            return response;
        }

        var mismatchedOrder = echoedOrderId is { } orderId
            && (!Guid.TryParseExact(claims.OrderId, "D", out var claimsOrderId) || claimsOrderId != orderId);
        return mismatchedOrder || (echoedRevision is { } revision && claims.Revision != revision)
            ? throw CommerceRpc.Error(CommerceErrorCodes.InvalidRequest)
            : response;
    }

    private async Task<GetCurrentLicenseResponse> GetCurrentLicenseAsync(GetCurrentLicenseRequest request, ServerCallContext context)
    {
        var tenantId = RequireTenant(request.TenantId, context);
        var orderId = RequireUuid(request.OrderId);
        var subscriptionId = RequireUuid(request.SubscriptionId);
        RequireBindingUuid(context, CommerceAuth.OrderBindingMetadataKey, orderId);
        RequireBindingUuid(context, CommerceAuth.SubscriptionBindingMetadataKey, subscriptionId);
        RequireBindingRevision(context, CommerceAuth.DesiredRevisionBindingMetadataKey, request.DesiredRevision);
        var result = await bus.InvokeForTenantAsync<ErrorOr<LicenseEnvelopeView>>(
            tenantId,
            LicensingProtoMapper.ToQuery(request, tenantId, orderId, subscriptionId),
            context.CancellationToken).ConfigureAwait(false);
        return result.IsError
            ? throw await FailureAsync(result.Errors, context).ConfigureAwait(false)
            : LicensingProtoMapper.ToResponse(result.Value);
    }

    private async Task<VerifyLicenseResponse> VerifyLicenseAsync(VerifyLicenseRequest request, ServerCallContext context)
    {
        var tenantId = RequireTenant(request.ExpectedTenantId, context);
        if (!Guid.TryParseExact(request.ExpectedSubscriptionId, "D", out var expectedSubscriptionId))
        {
            throw CommerceRpc.Error(CommerceErrorCodes.InvalidRequest);
        }

        RequireBindingUuid(context, CommerceAuth.SubscriptionBindingMetadataKey, expectedSubscriptionId);
        var echoedOrderId = OptionalBindingUuid(context, CommerceAuth.OrderBindingMetadataKey);
        var echoedRevision = OptionalBindingRevision(context, CommerceAuth.DesiredRevisionBindingMetadataKey);
        var result = await bus.InvokeForTenantAsync<ErrorOr<LicenseVerificationView>>(
            tenantId,
            LicensingProtoMapper.ToQuery(request, tenantId, expectedTenantId: tenantId),
            context.CancellationToken).ConfigureAwait(false);
        return result.IsError
            ? throw await FailureAsync(result.Errors, context).ConfigureAwait(false)
            : VerifiedResponse(result.Value, echoedOrderId, echoedRevision);
    }

    private string RequireTenant(string requestedTenantId, ServerCallContext context)
    {
        if (!Guid.TryParseExact(requestedTenantId, "D", out var requested))
        {
            throw CommerceRpc.Error(CommerceErrorCodes.InvalidRequest);
        }

        var canonical = requested.ToString("D");
        var boundTenant = CommerceAuth.RequireBindingMetadata(context, CommerceAuth.TenantBindingMetadataKey);
        if (!Guid.TryParseExact(boundTenant, "D", out var bound) || bound != requested)
        {
            throw CommerceRpc.Error(CommerceErrorCodes.Forbidden);
        }

        string scopeTenant;
        try
        {
            scopeTenant = operation.Scope.TenantId ?? string.Empty;
        }
        catch (InvalidOperationException)
        {
            scopeTenant = string.Empty;
        }

        return string.Equals(scopeTenant, canonical, StringComparison.Ordinal)
            && !HasMismatchedOrganization(context, canonical)
            ? canonical
            : throw CommerceRpc.Error(CommerceErrorCodes.Forbidden);
    }
}
