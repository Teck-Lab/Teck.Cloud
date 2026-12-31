using FluentValidation;
using SharedKernel.Infrastructure.Http;

namespace Teck.Cloud.SampleDomain.SampleService.Host.Composition;

/// <summary>Maps deterministic Application validation failures to the shared public validation problem.</summary>
public sealed class SampleServicePublicProblemContract : IPublicProblemContract
{
    /// <inheritdoc/>
    public IResult? ForException(Exception exception, CancellationToken requestAborted) =>
        exception is ValidationException validation
            ? ValidationProblems.FromValidationFailures(validation.Errors)
            : null;

    /// <inheritdoc/>
    public IResult? ForEmptyStatus(int statusCode) => null;
}
