using FastEndpoints;
using FluentValidation;

namespace Teck.Cloud.Commerce.Orders.Host.Http.DecideAdminCommerceOrder;

/// <summary>Validates the DecideAdminCommerceOrder body before dispatch.</summary>
public sealed class DecideAdminCommerceOrderValidator : Validator<DecideAdminCommerceOrderRequest>
{
    /// <summary>Initializes a new instance of the <see cref="DecideAdminCommerceOrderValidator"/> class.</summary>
    public DecideAdminCommerceOrderValidator()
    {
        _ = RuleFor(req => req.Decision).Must(value =>
            string.Equals(value, "approve", StringComparison.Ordinal) || string.Equals(value, "reject", StringComparison.Ordinal));
        _ = RuleFor(req => req.Reason).NotEmpty().Must(value => value?.Trim().Length <= 512);
        _ = RuleFor(req => req.ExpectedRevision).GreaterThan(0U);
    }
}
