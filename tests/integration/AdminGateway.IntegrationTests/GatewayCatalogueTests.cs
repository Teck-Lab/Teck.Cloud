using System.Text.Json;
using System.Text.Json.Nodes;
using Shouldly;
using Teck.Cloud.Commerce.Contracts;
using Teck.Cloud.Commerce.Gateway.Proxy;
using Teck.Cloud.Commerce.Gateway.Proxy.ApiCatalogue;
using Xunit;

namespace AdminGateway.IntegrationTests;

/// <summary>Checks gateway-specific projection against a combined upstream surface.</summary>
public sealed class GatewayCatalogueTests
{
    /// <summary>Only the selected gateway's operations and their referenced schemas survive.</summary>
    /// <param name="admin">Whether this is the staff gateway.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SeparatesGatewaySurfaces(bool admin)
    {
        var source = new JsonObject();
        var paths = new JsonObject();
        foreach (var route in AdminCommerceRoutes.PublicRoutes.Concat(CustomerCommerceRoutes.PublicRoutes))
        {
            paths[route.Path] ??= new JsonObject();
            var name = route.Path.StartsWith("/v1/admin/", StringComparison.Ordinal) ? "Internal" : "Partner";
            paths[route.Path]![route.Method.ToLowerInvariant()] = new JsonObject
            {
                ["operationId"] = route.RouteId,
                ["responses"] = new JsonObject { ["$ref"] = "#/components/schemas/" + name },
            };
        }

        source["paths"] = paths;
        source["components"] = JsonNode.Parse("""{"schemas":{"Partner":{"$ref":"#/components/schemas/Shared"},"Internal":{"$ref":"#/components/schemas/Shared"},"Shared":{"$ref":"#/components/schemas/Shared"},"Unused":{}}}""");
        var identity = new CommerceAuthOptions { ServerUrl = new Uri("https://identity.test"), Realm = "test" };
        var catalogue = new GatewayCatalogue(admin, identity);
        var result = catalogue.Project(ApiCatalogueDocumentResult.Found(JsonSerializer.SerializeToUtf8Bytes(source), isStale: true));
        result.Kind.ShouldBe(ApiCatalogueDocumentResultKind.Found);
        result.IsStale.ShouldBeTrue();
        using var document = JsonDocument.Parse(result.Bytes!);
        var root = document.RootElement;
        var ids = root.GetProperty("paths").EnumerateObject().SelectMany(path => path.Value.EnumerateObject())
            .Select(method => method.Value.GetProperty("operationId").GetString()).Order(StringComparer.Ordinal);
        ids.ShouldBe((admin ? AdminCommerceRoutes.RouteIds() : CustomerCommerceRoutes.RouteIds()).Order(StringComparer.Ordinal));
        var components = root.GetProperty("components");
        var schemas = components.GetProperty("schemas").EnumerateObject().Select(property => property.Name);
        schemas.ShouldBe([admin ? "Internal" : "Partner", "Shared"]);
        var flow = components.GetProperty("securitySchemes").GetProperty("Keycloak").GetProperty("flows").GetProperty("authorizationCode");
        flow.GetProperty("scopes").TryGetProperty("organization", out _).ShouldBe(!admin);

        _ = paths.Remove(AdminCommerceRoutes.PublicRoutes[0].Path);
        catalogue.Project(ApiCatalogueDocumentResult.Found(JsonSerializer.SerializeToUtf8Bytes(source), isStale: false)).Kind
            .ShouldBe(admin ? ApiCatalogueDocumentResultKind.Unavailable : ApiCatalogueDocumentResultKind.Found);
    }
}
