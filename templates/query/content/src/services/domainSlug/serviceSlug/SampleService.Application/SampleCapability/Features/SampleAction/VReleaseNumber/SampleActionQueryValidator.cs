using FluentValidation;

namespace Teck.Cloud.SampleDomain.SampleService.Application.SampleCapability.Features.SampleAction.VReleaseNumber;

/// <summary>Validates SampleAction independently of the transport.</summary>
public sealed class SampleActionQueryValidator : AbstractValidator<SampleActionQuery>
{
    /// <summary>Initializes a new instance of the <see cref="SampleActionQueryValidator"/> class.</summary>
    public SampleActionQueryValidator()
    {
        _ = RuleFor(message => message.TenantId).NotEmpty();
        _ = RuleFor(message => message.Id).NotEmpty();
    }
}
