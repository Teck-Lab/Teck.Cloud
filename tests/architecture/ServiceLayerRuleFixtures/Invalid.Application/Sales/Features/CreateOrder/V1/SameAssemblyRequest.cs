namespace ArchitectureRuleFixtures.Invalid.Application.Sales.Features.CreateOrder.V1;

/// <summary>Non-command Application type used to prove same-assembly validators stay in their request slice.</summary>
/// <param name="Name">The fixture name.</param>
public sealed record SameAssemblyRequest(string Name);
