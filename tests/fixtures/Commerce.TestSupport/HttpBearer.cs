namespace Commerce.TestSupport;

/// <summary>Obtains a new delegated credential per HTTP request or sends an explicit raw credential for boundary tests.</summary>
/// <param name="issue">Supplies the credential immediately before dispatch.</param>
internal sealed class HttpBearer(Func<CancellationToken, Task<string>> issue)
{
    public static implicit operator HttpBearer(string token)
    {
        return new HttpBearer(_ => Task.FromResult(token));
    }

    internal Task<string> IssueAsync(CancellationToken cancellationToken) => issue(cancellationToken);
}
