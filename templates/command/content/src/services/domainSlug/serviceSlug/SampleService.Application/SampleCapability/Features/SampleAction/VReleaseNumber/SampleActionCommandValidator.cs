using FluentValidation;

namespace Teck.Cloud.SampleDomain.SampleService.Application.SampleCapability.Features.SampleAction.VReleaseNumber;

/// <summary>Validates SampleAction independently of the transport.</summary>
public sealed class SampleActionCommandValidator : AbstractValidator<SampleActionCommand>
{
    /// <summary>Initializes a new instance of the <see cref="SampleActionCommandValidator"/> class.</summary>
    public SampleActionCommandValidator()
    {
        _ = RuleFor(message => message.TenantId).NotEmpty();
        _ = RuleFor(message => message.Id).NotEmpty();
    }
}
