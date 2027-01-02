namespace SharedKernel.Api.TestHost;

/// <summary>Test-only dependency exception recognized by the shared public problem fixture.</summary>
public sealed class PublicProblemDependencyException : Exception
{
    /// <summary>Initializes a new instance of the <see cref="PublicProblemDependencyException"/> class.</summary>
    public PublicProblemDependencyException()
    {
    }

    /// <summary>Initializes a new instance of the <see cref="PublicProblemDependencyException"/> class with a message.</summary>
    /// <param name="message">The fixture detail.</param>
    public PublicProblemDependencyException(string message)
        : base(message)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="PublicProblemDependencyException"/> class with a message and inner exception.</summary>
    /// <param name="message">The fixture detail.</param>
    /// <param name="innerException">The fixture inner exception.</param>
    public PublicProblemDependencyException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
