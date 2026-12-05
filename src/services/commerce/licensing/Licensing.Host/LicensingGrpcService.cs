using System.Text.Json;
using ErrorOr;
using Grpc.Core;
using Keycloak.AuthServices.Common.Claims;
using Microsoft.AspNetCore.Authorization;
using SharedKernel.Core.MultiTenancy;
using Teck.Cloud.Commerce.Contracts;
using Teck.Cloud.Commerce.Licensing.Application.Entitlements.ReadModels;
using Teck.Cloud.Commerce.Licensing.V1;
using Wolverine;
using LicensingService = Teck.Cloud.Commerce.Licensing.V1.Licensing;

namespace Teck.Cloud.Commerce.Licensing.Host;

/// <summary>Internal workload gRPC surface; only authenticated Commerce licensers are authorized.</summary>
/// <param name="bus">Wolverine request/response dispatch.</param>
/// <param name="operation">The tenant scope established by the shared Commerce interceptor.</param>
[Authorize(Policy = CommerceAuth.LicenseReadPolicy)]
public sealed class LicensingGrpcService(IMessageBus bus, OperationContext operation) : LicensingService.LicensingBase
{
    /// <inheritdoc/>
    public override Task<GetCurrentLicenseResponse> GetCurrentLicense(GetCurrentLicenseRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        return GetCurrentLicenseAsync(request, context);
    }

    /// <inheritdoc/>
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

    private async Task<GetCurrentLicenseResponse> GetCurrentLicenseAsync(GetCurrentLicenseRequest request, ServerCallContext context)
    {
        var tenantId = RequireTenant(request.TenantId, context);
        var orderId = RequireUuid(request.OrderId);
        var subscriptionId = RequireUuid(request.SubscriptionId);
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
        var result = await bus.InvokeForTenantAsync<ErrorOr<LicenseVerificationView>>(
            tenantId,
            LicensingProtoMapper.ToQuery(request, tenantId, expectedTenantId: tenantId),
            context.CancellationToken).ConfigureAwait(false);
        return result.IsError
            ? throw await FailureAsync(result.Errors, context).ConfigureAwait(false)
            : LicensingProtoMapper.ToResponse(result.Value);
    }

    private string RequireTenant(string requestedTenantId, ServerCallContext context)
    {
        if (!Guid.TryParseExact(requestedTenantId, "D", out var requested))
        {
            throw CommerceRpc.Error(CommerceErrorCodes.InvalidRequest);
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

        var canonical = requested.ToString("D");
        return string.Equals(scopeTenant, canonical, StringComparison.Ordinal)
            && !HasMismatchedOrganization(context, canonical)
            ? canonical
            : throw CommerceRpc.Error(CommerceErrorCodes.Forbidden);
    }
}
