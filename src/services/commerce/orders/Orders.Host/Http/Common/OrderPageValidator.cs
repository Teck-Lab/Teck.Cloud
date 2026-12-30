using FastEndpoints;
using FluentValidation;

namespace Teck.Cloud.Commerce.Orders.Host.Http.Common;

/// <summary>Keeps an explicit empty page-size query from reaching dispatch without a value.</summary>
public sealed class OrderPageValidator : Validator<OrderPageRequest>
{
    /// <summary>Initializes a new instance of the <see cref="OrderPageValidator"/> class.</summary>
    public OrderPageValidator()
    {
        _ = RuleFor(request => request.Limit).NotNull();
    }
}
