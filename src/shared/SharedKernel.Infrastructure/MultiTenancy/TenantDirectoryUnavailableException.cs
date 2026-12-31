namespace SharedKernel.Infrastructure.MultiTenancy;

/// <summary>Reports a recognized tenant-directory dependency failure that callers must treat as unavailable.</summary>
public sealed class TenantDirectoryUnavailableException : Exception
{
    /// <summary>
    /// Initializes a new instance of the <see cref="TenantDirectoryUnavailableException"/> class.
    /// </summary>
    public TenantDirectoryUnavailableException()
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="TenantDirectoryUnavailableException"/> class with a specified error message.
    /// </summary>
    /// <param name="message">The error message.</param>
    public TenantDirectoryUnavailableException(string message)
        : base(message)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="TenantDirectoryUnavailableException"/> class with a specified error message and a reference to the inner exception.
    /// </summary>
    /// <param name="message">The error message.</param>
    /// <param name="innerException">The inner exception.</param>
    public TenantDirectoryUnavailableException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
