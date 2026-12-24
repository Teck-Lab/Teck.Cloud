namespace Commerce.IntegrationTests.Infrastructure;

/// <summary>Attaches the monolith four-host stack to the shared disposable Keycloak fixture.</summary>
internal static class CommerceKeycloakStackExtensions
{
    /// <summary>Starts the shared real commerce stack once for the collection.</summary>
    /// <param name="keycloak">The shared identity fixture.</param>
    /// <param name="cancellationToken">Operation cancellation.</param>
    /// <returns>The running stack.</returns>
    internal static async Task<CommerceStack> StackAsync(
        this CommerceKeycloakFixture keycloak,
        CancellationToken cancellationToken)
    {
        if (keycloak.AttachedStack is CommerceStack existing)
        {
            return existing;
        }

        await keycloak.StackGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            keycloak.AttachedStack ??= await CommerceStack.StartAsync(keycloak, cancellationToken).ConfigureAwait(false);
            return (CommerceStack)keycloak.AttachedStack;
        }
        finally
        {
            _ = keycloak.StackGate.Release();
        }
    }
}
