using System.Text;
using System.Text.Json;
using Shouldly;
using Teck.Cloud.Commerce.Contracts;
using Teck.Cloud.Commerce.Gateway.Proxy.ApiCatalogue;
using Xunit;

namespace AdminGateway.IntegrationTests;

/// <summary>Checks gateway-specific discovery and projection.</summary>
public sealed class GatewayCatalogueTests
{
    private static readonly Uri Origin = new("https://orders.test");

    /// <summary>Only audience publications can be fetched, and only from the YARP origin.</summary>
    [Fact]
    public void DiscoversOnlyOwnAudienceAtTrustedOrigin()
    {
        const string Index = """[{"name":"orders-admin-v3","title":"Orders v3","audience":"admin","url":"https://other.test"},{"name":"orders-customer-v2","title":"Orders v2","audience":"customer"}]""";
        var binding = Bind(Index).ShouldHaveSingleItem();
        binding.DocumentAddress.ShouldBe(new Uri(Origin, "/openapi/orders-admin-v3.json"));
        binding.MajorVersion.ShouldBe(3);
        binding.Title.ShouldBe("Orders v3");
        Bind(Index.Replace("orders-admin-v3", "../other-admin-v3", StringComparison.Ordinal)).ShouldBeEmpty();
        Bind(Index.Replace("orders-admin-v3", "products-admin-v3", StringComparison.Ordinal)).ShouldBeEmpty();
        Bind(Index.Replace("orders-admin-v3", "orders-customer-v3", StringComparison.Ordinal)).ShouldBeEmpty();
        Bind("invalid").ShouldBeEmpty();
    }

    /// <summary>Only reachable schemas survive and a cross-audience path invalidates the response.</summary>
    [Fact]
    public void ValidatesAudienceBeforeProjection()
    {
        var binding = Bind("""[{"name":"orders-admin-v3","title":"Orders v3","audience":"admin"}]""").ShouldHaveSingleItem();
        const string Source = """{"openapi":"3.1.0","info":{"title":"Orders","version":"3.0.0"},"x-teck-document-id":"orders-admin-v3","paths":{"/v3/admin/commerce/new":{"get":{"operationId":"future","responses":{"$ref":"#/components/schemas/Staff"}}}},"components":{"schemas":{"Staff":{"$ref":"#/components/schemas/Shared"},"Shared":{"$ref":"#/components/schemas/Shared"},"Unused":{}}}}""";
        var wrong = Source.Replace("/v3/admin/", "/v3/", StringComparison.Ordinal);
        ApiCatalogueDocumentValidator.TryValidate(Encoding.UTF8.GetBytes(wrong), binding, out _).ShouldBeFalse();
        ApiCatalogueDocumentValidator.TryValidate(Encoding.UTF8.GetBytes(Source), binding, out var validated).ShouldBeTrue();
        var identity = new CommerceAuthOptions { ServerUrl = new Uri("https://identity.test"), Realm = "test" };
        var catalogue = new GatewayCatalogue(admin: true, identity);
        var result = catalogue.Project(ApiCatalogueDocumentResult.Found(validated, isStale: true));
        result.Kind.ShouldBe(ApiCatalogueDocumentResultKind.Found);
        result.IsStale.ShouldBeTrue();
        using var document = JsonDocument.Parse(result.Bytes);
        var components = document.RootElement.GetProperty("components");
        var schemas = components.GetProperty("schemas").EnumerateObject().Select(property => property.Name);
        schemas.ShouldBe(["Staff", "Shared"]);
        var flow = components.GetProperty("securitySchemes").GetProperty("Keycloak").GetProperty("flows").GetProperty("authorizationCode");
        flow.GetProperty("scopes").TryGetProperty("organization", out _).ShouldBeFalse();
    }

    private static IReadOnlyList<ApiCatalogueDocumentBinding> Bind(string index) =>
        ApiCatalogueDiscovery.Bind(Encoding.UTF8.GetBytes(index), "orders", Origin, CommercePaths.Admin, "admin", ApiCatalogueTrustPolicy.Disabled);
}
