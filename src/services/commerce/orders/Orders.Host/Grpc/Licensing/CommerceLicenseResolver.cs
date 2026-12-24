using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using ErrorOr;
using Grpc.Core;
using SharedKernel.Core.MultiTenancy;
using Teck.Cloud.Commerce.Contracts;
using Teck.Cloud.Commerce.Orders.Application.Orders.Features.GetCustomerOrder.V1;
using Teck.Cloud.Commerce.Orders.Application.Orders.Responses;
using Teck.Cloud.Commerce.Orders.Domain.Common;
using Wolverine;
using LicensingRpc = Teck.Cloud.Commerce.Licensing.V2;

namespace Teck.Cloud.Commerce.Orders.Host.Grpc.Licensing;

/// <summary>Resolves the confirmed customer license envelope for one active order.</summary>
/// <remarks>
/// The initial lookup may be resolved by exactly one scoped order reread when Licensing reports
/// NOT_FOUND. A scoped FORBIDDEN from the initial lookup or the Orders reread remains an ordinary
/// forbidden result; after a successful reread, any confirmation failure makes the whole response
/// dependency-unavailable. Every other non-OK, malformed, trailered-success or missing result
/// fails closed as dependency-unavailable.
/// </remarks>
public sealed class CommerceLicenseResolver
{
    private const int MaximumDocumentLength = 16_384;
    private const int MaximumKeyIdLength = 64;

    private static readonly TimeSpan LicenseDeadline = TimeSpan.FromSeconds(2);

    private readonly LicensingRpc.Licensing.LicensingClient _client;
    private readonly IMessageBus _bus;
    private readonly OperationContext _operation;

    /// <summary>Initializes a new instance of the <see cref="CommerceLicenseResolver"/> class.</summary>
    /// <param name="client">The generated Licensing client with workload call credentials.</param>
    /// <param name="bus">The local message bus used for the single scoped order reread.</param>
    /// <param name="operation">The interceptor-established operation identity.</param>
    public CommerceLicenseResolver(
        LicensingRpc.Licensing.LicensingClient client,
        IMessageBus bus,
        OperationContext operation)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(bus);
        ArgumentNullException.ThrowIfNull(operation);
        _client = client;
        _bus = bus;
        _operation = operation;
    }

    /// <summary>Resolves one order's customer projection.</summary>
    /// <param name="order">The scoped application projection.</param>
    /// <param name="cancellationToken">Request cancellation.</param>
    /// <returns>The confirmed projection, or a stable scoped/not-found or dependency error.</returns>
    internal async Task<ErrorOr<ResolvedOrder>> ResolveAsync(CustomerOrderDto order, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(order);
        if (order.Status != OrderStatus.Active)
        {
            return new ResolvedOrder(order, License: null);
        }

        var desired = order.DesiredRevision;
        if (desired is not > 0)
        {
            return DependencyUnavailable();
        }

        var tenant = Tenant();
        if (tenant is null)
        {
            return DependencyUnavailable();
        }

        var initial = await LookupAsync(tenant, order, desired.Value, cancellationToken).ConfigureAwait(false);
        return initial.IsError
            ? await InitialFailureAsync(order, tenant, initial.FirstError, cancellationToken).ConfigureAwait(false)
            : new ResolvedOrder(order, initial.Value);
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

    private static LicensingRpc.LicenseEnvelope? ValidatedEnvelope(LicensingRpc.LicenseEnvelope? envelope)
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
            _ = envelope.ExpiresAt.ToDateTimeOffset();
            return envelope;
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

    private async Task<ErrorOr<LicensingRpc.LicenseEnvelope>> LookupAsync(
        string tenant,
        CustomerOrderDto order,
        uint generation,
        CancellationToken cancellationToken)
    {
        try
        {
            var call = _client.GetCurrentLicenseAsync(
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
            return envelope is null
                ? DependencyUnavailable()
                : (ErrorOr<LicensingRpc.LicenseEnvelope>)envelope;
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

    private async Task<ErrorOr<ResolvedOrder>> InitialFailureAsync(
        CustomerOrderDto order,
        string tenant,
        Error error,
        CancellationToken cancellationToken) =>
        error.Code switch
        {
            CommerceErrorCodes.NotFound => await RereadAsync(order, tenant, cancellationToken).ConfigureAwait(false),
            CommerceErrorCodes.Forbidden => ScopedForbidden(),
            _ => DependencyUnavailable(),
        };

    private async Task<ErrorOr<ResolvedOrder>> RereadAsync(
        CustomerOrderDto original,
        string tenant,
        CancellationToken cancellationToken)
    {
        var subject = _operation.ActorId;
        if (string.IsNullOrWhiteSpace(subject))
        {
            return DependencyUnavailable();
        }

        ErrorOr<CustomerOrderDto> reread;
        try
        {
            reread = await _bus.InvokeForTenantAsync<ErrorOr<CustomerOrderDto>>(
                tenant,
                new GetCustomerOrderQuery(tenant, subject, original.OrderId),
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (IsDependencyFailure(exception))
        {
            return DependencyUnavailable();
        }

        if (reread.IsError)
        {
            return reread.FirstError.Code switch
            {
                CommerceErrorCodes.NotFound => ScopedNotFound(),
                CommerceErrorCodes.Forbidden => ScopedForbidden(),
                _ => DependencyUnavailable(),
            };
        }

        var latest = reread.Value;
        if (latest.OrderId != original.OrderId)
        {
            return DependencyUnavailable();
        }

        if (latest.Status != OrderStatus.Active)
        {
            return new ResolvedOrder(latest, License: null);
        }

        var desired = latest.DesiredRevision;
        if (desired is not > 0)
        {
            return DependencyUnavailable();
        }

        var confirmation = await LookupAsync(tenant, latest, desired.Value, cancellationToken).ConfigureAwait(false);
        return confirmation.IsError
            ? DependencyUnavailable()
            : new ResolvedOrder(latest, confirmation.Value);
    }

    private string? Tenant()
    {
        try
        {
            return _operation.Scope.TenantId;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>A resolved customer order and its confirmed license, if active.</summary>
    /// <param name="Order">The scoped projection, potentially replaced by the single reread.</param>
    /// <param name="License">The validated current envelope only for an active order.</param>
    internal readonly record struct ResolvedOrder(CustomerOrderDto Order, LicensingRpc.LicenseEnvelope? License);
}
