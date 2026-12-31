using FluentValidation;

namespace Teck.Cloud.SampleDomain.SampleService.Application.SampleCapability.Features.SampleAction.VReleaseNumber;

/// <summary>Validates deterministic SampleAction input independently of the transport.</summary>
public sealed class SampleActionQueryValidator : AbstractValidator<SampleActionQuery>
{
    /// <summary>Initializes a new instance of the <see cref="SampleActionQueryValidator"/> class.</summary>
    public SampleActionQueryValidator()
    {
        // TenantId authority is established by tenant middleware; value rules belong here.
        _ = RuleFor(message => message.Id).NotEmpty();
    }
}
