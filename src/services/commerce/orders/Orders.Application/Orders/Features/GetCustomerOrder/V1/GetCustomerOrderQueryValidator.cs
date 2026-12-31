using FluentValidation;

namespace Teck.Cloud.Commerce.Orders.Application.Orders.Features.GetCustomerOrder.V1;

/// <summary>Validates the customer order lookup identifier before handler work.</summary>
public sealed class GetCustomerOrderQueryValidator : AbstractValidator<GetCustomerOrderQuery>
{
    /// <summary>Initializes a new instance of the <see cref="GetCustomerOrderQueryValidator"/> class.</summary>
    public GetCustomerOrderQueryValidator()
    {
        _ = RuleFor(query => query.OrderId).NotEmpty();
    }
}
