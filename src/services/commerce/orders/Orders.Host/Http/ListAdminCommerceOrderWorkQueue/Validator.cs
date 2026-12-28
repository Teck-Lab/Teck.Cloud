using FastEndpoints;
using FluentValidation;

namespace Teck.Cloud.Commerce.Orders.Host.Http.ListAdminCommerceOrderWorkQueue;

/// <summary>Validates the bounded work-queue filters, page size and cursor before dispatch.</summary>
public sealed class WorkQueuePageValidator : Validator<WorkQueuePageRequest>
{
    /// <summary>Initializes a new instance of the <see cref="WorkQueuePageValidator"/> class.</summary>
    public WorkQueuePageValidator()
    {
        _ = RuleFor(request => request.Status)
            .Must(static status => string.Equals(status, "awaiting_approval", StringComparison.Ordinal)
                || string.Equals(status, "paid_not_ready", StringComparison.Ordinal)
                || string.Equals(status, "activation_failed", StringComparison.Ordinal))
            .When(request => request.Status is not null);
        _ = RuleFor(request => request.MinAgeHours).InclusiveBetween(0, 8760).When(request => request.MinAgeHours is not null);
        _ = RuleFor(request => request.MaxAgeHours).InclusiveBetween(0, 8760).When(request => request.MaxAgeHours is not null);
        _ = RuleFor(request => request)
            .Must(static request => !(request.MinAgeHours.HasValue && request.MaxAgeHours.HasValue && request.MinAgeHours > request.MaxAgeHours))
            .WithMessage("The minimum age must not exceed the maximum age.");
        _ = RuleFor(request => request.Limit).NotNull().InclusiveBetween(1U, 100U);
        _ = RuleFor(request => request.Cursor)
            .NotEmpty()
            .MaximumLength(512)
            .When(request => request.Cursor is not null);
    }
}
