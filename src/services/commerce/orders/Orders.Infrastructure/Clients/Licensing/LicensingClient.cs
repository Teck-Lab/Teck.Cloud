using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using ErrorOr;
using Grpc.Core;
using Teck.Cloud.Commerce.Contracts;
using Teck.Cloud.Commerce.Orders.Application.Orders.Ports;
using Teck.Cloud.Commerce.Orders.Application.Orders.Responses;
using LicensingRpc = Teck.Cloud.Commerce.Licensing.V2;

namespace Teck.Cloud.Commerce.Orders.Infrastructure.Clients.Licensing;

/// <summary>Calls Licensing over authenticated private gRPC.</summary>
/// <param name="client">The generated client with workload credentials.</param>
public sealed class LicensingClient(LicensingRpc.Licensing.LicensingClient client) : ILicensingClient
{
    private const int MaximumDocumentLength = 16_384;
    private const int MaximumKeyIdLength = 64;

    private static readonly TimeSpan LicenseDeadline = TimeSpan.FromSeconds(2);

    /// <inheritdoc/>
    public Task<ErrorOr<ConfirmedLicense>> LookupAsync(
        string tenant,
        CustomerOrderDto order,
        uint generation,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(order);
        return LookupCoreAsync(tenant, order, generation, cancellationToken);
    }

    private static Error DependencyUnavailable() =>
        Error.Failure(CommerceErrorCodes.DependencyUnavailable, "The customer license projection is unavailable.");

    private static Error ScopedNotFound() =>
        Error.NotFound(CommerceErrorCodes.NotFound, "The order is not available.");

    private static Error ScopedForbidden() =>
        Error.Forbidden(CommerceErrorCodes.Forbidden, "The customer license projection is forbidden.");

    private static bool IsDependencyFailure(Exception exception) =>
        exception is RpcException
            or HttpRequestException
            or IOException
            or InvalidOperationException
            or JsonException
            or TimeoutException
            or DbException
            or OperationCanceledException;

    private static bool IsNotFound(RpcException error) =>
        string.Equals(CommerceRpc.ErrorCode(error), CommerceErrorCodes.NotFound, StringComparison.Ordinal);

    private static bool IsForbidden(RpcException error) =>
        string.Equals(CommerceRpc.ErrorCode(error), CommerceErrorCodes.Forbidden, StringComparison.Ordinal);

    private static ConfirmedLicense? ValidatedEnvelope(LicensingRpc.LicenseEnvelope? envelope)
    {
        if (envelope is null
            || string.IsNullOrWhiteSpace(envelope.Document)
            || envelope.Document.Length > MaximumDocumentLength
            || string.IsNullOrWhiteSpace(envelope.KeyId)
            || envelope.KeyId.Length > MaximumKeyIdLength
            || envelope.Revision == 0
            || envelope.ExpiresAt is null)
        {
            return null;
        }

        try
        {
            return new ConfirmedLicense(envelope.Document, envelope.KeyId, envelope.Revision, envelope.ExpiresAt.ToDateTime());
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    private static CallOptions BuildCallOptions(
        string tenant,
        CustomerOrderDto order,
        uint generation,
        CancellationToken cancellationToken)
    {
        var headers = new Metadata
        {
            { CommerceAuth.TenantBindingMetadataKey, tenant },
            { CommerceAuth.OrderBindingMetadataKey, order.OrderId.ToString("D") },
            { CommerceAuth.SubscriptionBindingMetadataKey, order.SubscriptionId.ToString("D") },
            { CommerceAuth.DesiredRevisionBindingMetadataKey, generation.ToString(CultureInfo.InvariantCulture) },
        };
        return new CallOptions(
            headers,
            deadline: DateTime.UtcNow.Add(LicenseDeadline),
            cancellationToken: cancellationToken);
    }

    private async Task<ErrorOr<ConfirmedLicense>> LookupCoreAsync(string tenant, CustomerOrderDto order, uint generation, CancellationToken cancellationToken)
    {
        try
        {
            var call = client.GetCurrentLicenseAsync(
                new LicensingRpc.GetCurrentLicenseRequest
                {
                    TenantId = tenant,
                    OrderId = order.OrderId.ToString("D"),
                    SubscriptionId = order.SubscriptionId.ToString("D"),
                    DesiredRevision = generation,
                },
                BuildCallOptions(tenant, order, generation, cancellationToken));
            var response = await call.ResponseAsync.ConfigureAwait(false);
            if (CommerceRpc.ReadErrorCode(call.GetStatus().StatusCode, call.GetTrailers()) is not null)
            {
                return DependencyUnavailable();
            }

            var envelope = ValidatedEnvelope(response.License);
            return envelope ?? (ErrorOr<ConfirmedLicense>)DependencyUnavailable();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (RpcException error) when (IsNotFound(error))
        {
            return ScopedNotFound();
        }
        catch (RpcException error) when (IsForbidden(error))
        {
            return ScopedForbidden();
        }
        catch (Exception exception) when (IsDependencyFailure(exception))
        {
            return DependencyUnavailable();
        }
    }
}
