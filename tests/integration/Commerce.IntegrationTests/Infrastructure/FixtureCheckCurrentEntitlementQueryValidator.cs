using FluentValidation;
using Teck.Cloud.Commerce.Orders.Application.Orders.Features.CheckCurrentEntitlement.V1;

namespace Commerce.IntegrationTests.Infrastructure;

/// <summary>Test-owned validator proving dynamic Wolverine validation and gRPC translation on the isolated host.</summary>
public sealed class FixtureCheckCurrentEntitlementQueryValidator : AbstractValidator<CheckCurrentEntitlementQuery>
{
    private static int _invocations;

    /// <summary>Initializes a new instance of the <see cref="FixtureCheckCurrentEntitlementQueryValidator"/> class.</summary>
    public FixtureCheckCurrentEntitlementQueryValidator()
    {
        _ = RuleFor(query => query.DesiredRevision)
            .Must(revision =>
            {
                _ = Interlocked.Increment(ref _invocations);
                return revision != uint.MaxValue;
            })
            .WithMessage("fixture-validation-rejected");
    }

    /// <summary>Gets the number of rule evaluations observed by this fixture process.</summary>
    internal static int Invocations => Volatile.Read(ref _invocations);

    /// <summary>Resets the observed count before one isolated proof.</summary>
    internal static void Reset() => _ = Interlocked.Exchange(ref _invocations, 0);
}
