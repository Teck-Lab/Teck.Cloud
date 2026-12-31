namespace SharedKernel.Infrastructure.Messaging;

/// <summary>Reports a permanent tenant-scope or authoritative-active-tenant admission failure.</summary>
public sealed class TenantMessageScopeException : Exception
{
    /// <summary>Initializes a new instance of the <see cref="TenantMessageScopeException"/> class.</summary>
    public TenantMessageScopeException()
    {
    }

    /// <summary>Initializes a new instance of the <see cref="TenantMessageScopeException"/> class with a safe detail.</summary>
    /// <param name="message">The safe diagnostic message.</param>
    public TenantMessageScopeException(string message)
        : base(message)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="TenantMessageScopeException"/> class with a safe detail and inner exception.</summary>
    /// <param name="message">The safe diagnostic message.</param>
    /// <param name="innerException">The underlying exception.</param>
    public TenantMessageScopeException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
