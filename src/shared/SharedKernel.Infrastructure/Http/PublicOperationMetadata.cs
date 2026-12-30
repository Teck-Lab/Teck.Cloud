namespace SharedKernel.Infrastructure.Http;

/// <summary>Opts an eligible public business operation into shared exception and empty-auth problem handling.</summary>
public sealed class PublicOperationMetadata
{
    private PublicOperationMetadata()
    {
    }

    /// <summary>Gets the shared metadata marker for an eligible public operation.</summary>
    public static PublicOperationMetadata Instance { get; } = new();
}
