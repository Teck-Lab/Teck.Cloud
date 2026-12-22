using Commerce.IntegrationTests.Infrastructure;
using Shouldly;
using Xunit;

namespace Commerce.IntegrationTests.Tests;

/// <summary>Regenerates the committed Wolverine handler sources for both commerce hosts from one disposable candidate copy.</summary>
/// <param name="keycloak">The shared disposable identity provider.</param>
[Collection(CommerceIntegrationSuite.Name)]
public sealed class CommerceHandlerGenerationTests(CommerceKeycloakFixture keycloak)
{
    private const string OrdersGeneratedDirectory = "src/services/commerce/orders/Orders.Host/Internal/Generated/";

    private const string LicensingGeneratedDirectory = "src/services/commerce/licensing/Licensing.Host/Internal/Generated/";

    private const string OrdersReleaseWitnessDirectory = "src/services/commerce/orders/Orders.Host/obj/Release/";

    private const string LicensingReleaseWitnessDirectory = "src/services/commerce/licensing/Licensing.Host/obj/Release/";

    /// <summary>Regenerates both hosts through the locked opt-in CLI while proving the ordinary Release build survived in the same tree.</summary>
    /// <returns>The generation assertion task.</returns>
    [Fact]
    public async Task GenerateCommerceHandlers()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var root = CommerceHandlerGeneration.ResolveRoot();
        await using var stack = await CommerceStack.StartDependenciesAsync(keycloak, cancellationToken).ConfigureAwait(true);
        await new CommerceHandlerGeneration(root, stack).RunAsync(cancellationToken).ConfigureAwait(true);
        var evidence = CommerceSourceGeneration.ReadValidatedEvidence(root, ["Orders", "Licensing"]);
        foreach (var generated in evidence.Generated)
        {
            generated.Host.ShouldBeOneOf("Orders", "Licensing");
            var expectedDirectory = string.Equals(generated.Host, "Orders", StringComparison.Ordinal)
                ? OrdersGeneratedDirectory
                : LicensingGeneratedDirectory;
            generated.RegistryFile.ShouldStartWith(expectedDirectory);
            generated.Files.ShouldAllBe(file => file.Path.StartsWith(expectedDirectory, StringComparison.Ordinal));
        }

        evidence.NormalWitnesses.Any(witness => string.Equals(witness.Host, "Orders", StringComparison.Ordinal)
            && witness.RelativePath.StartsWith(OrdersReleaseWitnessDirectory, StringComparison.Ordinal))
            .ShouldBeTrue("Orders generation evidence must retain its ordinary Release witness.");
        evidence.NormalWitnesses.Any(witness => string.Equals(witness.Host, "Licensing", StringComparison.Ordinal)
            && witness.RelativePath.StartsWith(LicensingReleaseWitnessDirectory, StringComparison.Ordinal))
            .ShouldBeTrue("Licensing generation evidence must retain its ordinary Release witness.");
    }
}
