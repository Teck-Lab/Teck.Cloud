using FluentValidation;

namespace Teck.Cloud.Commerce.Orders.Application.Orders.Features.ListAdminOrderWorkQueue.V1;

/// <summary>Validates the bounded work-queue filters, page size and cursor before handler work.</summary>
public sealed class ListAdminOrderWorkQueueQueryValidator : AbstractValidator<ListAdminOrderWorkQueueQuery>
{
    private const int MinimumAgeHours = 0;
    private const int MaximumAgeHours = 8760;
    private const int MaximumCursorLength = 512;

    /// <summary>Initializes a new instance of the <see cref="ListAdminOrderWorkQueueQueryValidator"/> class.</summary>
    public ListAdminOrderWorkQueueQueryValidator()
    {
        _ = RuleFor(query => query.Status)
            .Must(static status => string.Equals(status, StaffWorkspaceProjectionStatus.AwaitingApproval, StringComparison.Ordinal)
                || string.Equals(status, StaffWorkspaceProjectionStatus.PaidNotReady, StringComparison.Ordinal)
                || string.Equals(status, StaffWorkspaceProjectionStatus.ActivationFailed, StringComparison.Ordinal))
            .When(query => query.Status is not null);
        _ = RuleFor(query => query.MinAgeHours).InclusiveBetween(MinimumAgeHours, MaximumAgeHours).When(query => query.MinAgeHours is not null);
        _ = RuleFor(query => query.MaxAgeHours).InclusiveBetween(MinimumAgeHours, MaximumAgeHours).When(query => query.MaxAgeHours is not null);
        _ = RuleFor(query => query.MinAgeHours)
            .Must((query, minAgeHours) => !(minAgeHours.HasValue && query.MaxAgeHours.HasValue && minAgeHours > query.MaxAgeHours))
            .WithMessage("The minimum age must not exceed the maximum age.");
        _ = RuleFor(query => query.Limit).NotNull().InclusiveBetween(1U, 100U);
        _ = RuleFor(query => query.Cursor)
            .NotEmpty()
            .MaximumLength(MaximumCursorLength)
            .When(query => query.Cursor is not null);
    }
}
