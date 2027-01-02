using FluentValidation;

namespace Teck.Cloud.Commerce.Orders.Application.Orders.Features.SearchAdminOrganizations.V1;

/// <summary>Validates the bounded organization-name search inputs before handler work.</summary>
public sealed class SearchAdminOrganizationsQueryValidator : AbstractValidator<SearchAdminOrganizationsQuery>
{
    /// <summary>Initializes a new instance of the <see cref="SearchAdminOrganizationsQueryValidator"/> class.</summary>
    public SearchAdminOrganizationsQueryValidator()
    {
        _ = RuleFor(query => query.Name)
            .Cascade(CascadeMode.Stop)
            .NotEmpty()
            .Length(2, 100)
            .Must(static name => name is not null && name.Trim().Length is >= 2 and <= 100)
            .WithMessage("The organization name must contain 2 to 100 characters after trimming.");
        _ = RuleFor(query => query.Limit).NotNull().InclusiveBetween(1U, 100U);
        _ = RuleFor(query => query.Cursor)
            .NotEmpty()
            .MaximumLength(512)
            .When(query => query.Cursor is not null);
    }
}
