using FastEndpoints;
using FluentValidation;

namespace Teck.Cloud.Commerce.Orders.Host.Http.ResolveAdminCommerceOrder;

/// <summary>Rejects a malformed exact order identifier before any authorized lookup.</summary>
public sealed class OrderLookupValidator : Validator<OrderLookupRequest>
{
    private const string CanonicalUuidPattern =
        "^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$";

    /// <summary>Initializes a new instance of the <see cref="OrderLookupValidator"/> class.</summary>
    public OrderLookupValidator()
    {
        _ = RuleFor(request => request.OrderId).Matches(CanonicalUuidPattern);
    }
}
