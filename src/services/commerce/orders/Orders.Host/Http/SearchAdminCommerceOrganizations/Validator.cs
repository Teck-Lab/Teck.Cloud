using FastEndpoints;
using FluentValidation;

namespace Teck.Cloud.Commerce.Orders.Host.Http.SearchAdminCommerceOrganizations;

/// <summary>Validates the bounded organization-name search inputs before dispatch.</summary>
public sealed class SearchOrganizationsValidator : Validator<SearchOrganizationsRequest>
{
    /// <summary>Initializes a new instance of the <see cref="SearchOrganizationsValidator"/> class.</summary>
    public SearchOrganizationsValidator()
    {
        _ = RuleFor(request => request.Name)
            .Cascade(CascadeMode.Stop)
            .NotEmpty()
            .Length(2, 100)
            .Must(static name => name is not null && name.Trim().Length is >= 2 and <= 100)
            .WithMessage("The organization name must contain 2 to 100 characters after trimming.");
        _ = RuleFor(request => request.Limit).NotNull().InclusiveBetween(1U, 100U);
        _ = RuleFor(request => request.Cursor)
            .NotEmpty()
            .MaximumLength(512)
            .When(request => request.Cursor is not null);
    }
}
