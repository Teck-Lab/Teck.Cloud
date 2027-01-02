using FluentValidation;

namespace Teck.Cloud.Commerce.Orders.Application.Orders.Features.ResolveAdminOrder.V1;

/// <summary>Rejects a malformed exact order identifier before any authorized lookup.</summary>
public sealed class ResolveAdminCommerceOrderQueryValidator : AbstractValidator<ResolveAdminCommerceOrderQuery>
{
    private const string CanonicalUuidPattern =
        "^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$";

    /// <summary>Initializes a new instance of the <see cref="ResolveAdminCommerceOrderQueryValidator"/> class.</summary>
    public ResolveAdminCommerceOrderQueryValidator()
    {
        _ = RuleFor(query => query.OrderId).Matches(CanonicalUuidPattern);
    }
}
