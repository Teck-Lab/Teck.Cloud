using ErrorOr;
using Teck.Cloud.Commerce.Orders.Application.Orders.Responses;

namespace Teck.Cloud.Commerce.Orders.Application.Orders.Ports;

/// <summary>Reads the license bound to a tenant, order and desired generation.</summary>
public interface ILicensingClient
{
    /// <summary>Requests a confirmed license from the internal Licensing service.</summary>
    /// <param name="tenant">Validated tenant identifier.</param>
    /// <param name="order">Scoped order and subscription identifiers.</param>
    /// <param name="generation">Desired license generation.</param>
    /// <param name="cancellationToken">Request cancellation.</param>
    /// <returns>The license or a stable commerce failure.</returns>
    Task<ErrorOr<ConfirmedLicense>> LookupAsync(string tenant, CustomerOrderDto order, uint generation, CancellationToken cancellationToken);
}
