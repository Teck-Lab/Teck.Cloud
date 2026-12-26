using FastEndpoints;
using FluentValidation;

namespace Teck.Cloud.Commerce.Orders.Host.Http.Common;

/// <summary>Validates an explicitly supplied page size before dispatch.</summary>
public sealed class OrderPageValidator : Validator<OrderPageRequest>
{
    /// <summary>Initializes a new instance of the <see cref="OrderPageValidator"/> class.</summary>
    public OrderPageValidator()
    {
        _ = RuleFor(request => request.Limit).NotNull().InclusiveBetween(1U, 100U);
    }
}
