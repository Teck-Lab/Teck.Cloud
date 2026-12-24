using FastEndpoints;
using FluentValidation;

namespace Teck.Cloud.Commerce.Orders.Host.Http.PutCommerceBasket;

/// <summary>Validates the PutCommerceBasket body before dispatch.</summary>
public sealed class PutCommerceBasketValidator : Validator<PutCommerceBasketRequest>
{
    /// <summary>Initializes a new instance of the <see cref="PutCommerceBasketValidator"/> class.</summary>
    public PutCommerceBasketValidator()
    {
        // FastEndpoints can bind a null body to an empty request. Revision zero is a valid new basket.
        _ = RuleFor(req => req.ExpectedRevision).NotNull();
        _ = When(req => req.Selection is not null, () =>
        {
            _ = RuleFor(req => req.Selection!.OfferId).NotEmpty();
            _ = RuleFor(req => req.Selection!.AddOnCodes).NotNull();
            _ = RuleForEach(req => req.Selection!.AddOnCodes).NotNull();
        });
    }
}
