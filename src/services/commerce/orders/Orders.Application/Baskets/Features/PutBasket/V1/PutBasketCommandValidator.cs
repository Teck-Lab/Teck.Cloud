using FluentValidation;

namespace Teck.Cloud.Commerce.Orders.Application.Baskets.Features.PutBasket.V1;

/// <summary>Validates a non-clear basket selection before handler work.</summary>
public sealed class PutBasketCommandValidator : AbstractValidator<PutBasketCommand>
{
    /// <summary>Initializes a new instance of the <see cref="PutBasketCommandValidator"/> class.</summary>
    public PutBasketCommandValidator()
    {
        // A null offer is the explicit clear-basket command; any supplied offer must be nonblank.
        _ = When(command => command.OfferId is not null, () => _ = RuleFor(command => command.OfferId).NotEmpty());
    }
}
