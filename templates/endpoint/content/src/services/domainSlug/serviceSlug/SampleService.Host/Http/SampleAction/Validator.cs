using FastEndpoints;
using FluentValidation;

namespace Teck.Cloud.SampleDomain.SampleService.Host.Http.SampleAction;

/// <summary>Validates the transport input.</summary>
public sealed class SampleActionValidator : Validator<SampleActionRequest>
{
    /// <summary>Initializes a new instance of the <see cref="SampleActionValidator"/> class.</summary>
    public SampleActionValidator()
    {
        _ = RuleFor(request => request.Id).NotEmpty();
    }
}
