using FluentValidation;

namespace Teck.Cloud.Commerce.Orders.Application.Orders.Features.GetAdminOrder.V1;

/// <summary>Validates the administrative order lookup identifier before handler work.</summary>
public sealed class GetAdminOrderQueryValidator : AbstractValidator<GetAdminOrderQuery>
{
    /// <summary>Initializes a new instance of the <see cref="GetAdminOrderQueryValidator"/> class.</summary>
    public GetAdminOrderQueryValidator()
    {
        _ = RuleFor(query => query.OrderId).NotEmpty();
    }
}
