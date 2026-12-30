using FastEndpoints;
using FluentValidation;

namespace Teck.Cloud.Commerce.Orders.Host.Http.PutCommerceBasket;

/// <summary>Keeps nullable body members from collapsing into clear-basket semantics at the HTTP boundary.</summary>
public sealed class PutCommerceBasketValidator : Validator<PutCommerceBasketRequest>
{
    /// <summary>Initializes a new instance of the <see cref="PutCommerceBasketValidator"/> class.</summary>
    public PutCommerceBasketValidator()
    {
        // FastEndpoints can bind a null body to an empty request. Revision zero is a valid new basket;
        // value rules live beside PutBasketCommand. Explicit null members still must not masquerade as clear.
        _ = RuleFor(req => req.ExpectedRevision).NotNull();
        _ = When(req => req.Selection is not null, () =>
        {
            _ = RuleFor(req => req.Selection!.OfferId).NotNull();
            _ = RuleFor(req => req.Selection!.AddOnCodes).NotNull();
            _ = RuleForEach(req => req.Selection!.AddOnCodes!).NotNull();
        });
        _ = When(
            req => req.Selection?.OfferId is not null && RejectsBeforeDispatch(req),
            () => _ = RuleFor(req => req.Selection!.OfferId).NotEmpty());
    }

    private static bool RejectsBeforeDispatch(PutCommerceBasketRequest request) =>
        request.ExpectedRevision is null
        || (request.Selection is not null
            && (request.Selection.AddOnCodes?.Any(static code => code is null) ?? true));
}
