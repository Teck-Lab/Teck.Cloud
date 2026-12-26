namespace Commerce.TestSupport;

/// <summary>The selected generated handler adapter removed by the adapter-only negative control.</summary>
/// <param name="FullName">The generated adapter's fully qualified type name.</param>
/// <param name="Name">The generated adapter's simple type name.</param>
public sealed record AdapterLoss(string FullName, string Name);
