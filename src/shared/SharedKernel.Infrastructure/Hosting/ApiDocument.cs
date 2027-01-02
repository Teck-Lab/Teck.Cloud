namespace SharedKernel.Infrastructure.Hosting;

/// <summary>A service-owned OpenAPI publication. The gateway chooses the origin.</summary>
/// <param name="Name">Stable document identifier.</param>
/// <param name="Title">Display label for Scalar.</param>
/// <param name="Audience">Intended gateway.</param>
public sealed record ApiDocument(string Name, string Title, string Audience);
