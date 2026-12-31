using FluentValidation;

namespace Teck.Cloud.Commerce.Orders.Application.Orders.Features.ListCustomerOrders.V1;

/// <summary>Validates the customer order page size before handler work.</summary>
public sealed class ListCustomerOrdersQueryValidator : AbstractValidator<ListCustomerOrdersQuery>
{
    /// <summary>Initializes a new instance of the <see cref="ListCustomerOrdersQueryValidator"/> class.</summary>
    public ListCustomerOrdersQueryValidator()
    {
        _ = RuleFor(query => query.Limit).InclusiveBetween(1U, 100U);
    }
}
