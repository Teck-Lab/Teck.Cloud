using FastEndpoints;
using FluentValidation;

namespace Teck.Cloud.Commerce.Orders.Host.Http.CreateCommerceOrder;

/// <summary>Validates checkout input before any order or payment work.</summary>
public sealed class CreateCommerceOrderValidator : Validator<CreateCommerceOrderRequest>
{
    /// <summary>Initializes a new instance of the <see cref="CreateCommerceOrderValidator"/> class.</summary>
    public CreateCommerceOrderValidator()
    {
        _ = RuleFor(req => req.Body).Must(body => body?.BasketRevision is not null).OverridePropertyName("basketRevision");
        _ = RuleFor(req => req.IdempotencyKey).Must(key => Guid.TryParseExact(key, "D", out _)).OverridePropertyName("Idempotency-Key");
    }
}
