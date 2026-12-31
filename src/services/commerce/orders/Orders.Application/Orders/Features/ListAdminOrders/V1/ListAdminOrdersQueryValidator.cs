using FluentValidation;

namespace Teck.Cloud.Commerce.Orders.Application.Orders.Features.ListAdminOrders.V1;

/// <summary>Validates the administrative order page size before handler work.</summary>
public sealed class ListAdminOrdersQueryValidator : AbstractValidator<ListAdminOrdersQuery>
{
    /// <summary>Initializes a new instance of the <see cref="ListAdminOrdersQueryValidator"/> class.</summary>
    public ListAdminOrdersQueryValidator()
    {
        _ = RuleFor(query => query.Limit).InclusiveBetween(1U, 100U);
    }
}
