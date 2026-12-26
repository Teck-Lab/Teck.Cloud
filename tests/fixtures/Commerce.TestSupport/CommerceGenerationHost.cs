namespace Commerce.TestSupport;

/// <summary>One commerce host input to the disposable source generator.</summary>
/// <param name="Name">The host display name used in diagnostics and evidence.</param>
/// <param name="ProjectPath">The repository-relative host project path.</param>
/// <param name="AssemblyName">The host assembly simple name used in the generator attestation.</param>
/// <param name="ServiceLocationTypes">The exact fully qualified service-location types allowed for the host.</param>
/// <param name="ExpectedHandlerIdentifier">The production handler identifier the generated output must reference.</param>
/// <param name="Arguments">Builds the production host arguments for the generator process environment.</param>
public sealed record CommerceGenerationHost(
    string Name,
    string ProjectPath,
    string AssemblyName,
    IReadOnlyList<string> ServiceLocationTypes,
    string ExpectedHandlerIdentifier,
    Func<string[]> Arguments);
