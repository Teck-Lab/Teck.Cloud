using FastEndpoints;
using FluentValidation;

namespace Teck.Cloud.Commerce.Orders.Host.Http.Common;

/// <summary>Rejects an empty order ID before dispatch.</summary>
public sealed class OrderByIdValidator : Validator<OrderByIdRequest>
{
    /// <summary>Initializes a new instance of the <see cref="OrderByIdValidator"/> class.</summary>
    public OrderByIdValidator()
    {
        _ = RuleFor(request => request.OrderId).NotEmpty();
    }
}
