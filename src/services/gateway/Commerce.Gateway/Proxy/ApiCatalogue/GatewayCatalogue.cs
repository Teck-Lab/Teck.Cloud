using System.Text.Json;
using System.Text.Json.Nodes;
using Scalar.AspNetCore;
using Teck.Cloud.Commerce.Contracts;

namespace Teck.Cloud.Commerce.Gateway.Proxy.ApiCatalogue;

/// <summary>Projects the generated service contract onto exactly one gateway's routes.</summary>
/// <param name="admin">Whether this gateway handles staff requests.</param>
/// <param name="identity">The trusted gateway realm configuration.</param>
internal sealed class GatewayCatalogue(bool admin, CommerceAuthOptions identity)
{
    private const string Scheme = "Keycloak";
    private const string SchemaPrefix = "#/components/schemas/";

    internal bool Admin => admin;

    internal void Configure(ScalarOptions options, IReadOnlyList<ApiCatalogueDocumentBinding> documents)
    {
        _ = options.WithOpenApiRoutePattern(ApiCatalogueContracts.OpenApiRoutePattern)
            .AddAuthorizationCodeFlow(Scheme, flow =>
            {
                flow.ClientId = (admin ? CommerceAuth.AdminWebClientId : CommerceAuth.CustomerWebClientId) + "-scalar";
                flow.Pkce = Pkce.Sha256;
                flow.SelectedScopes = admin ? ["openid"] : ["openid", "organization"];
            });
        foreach (var document in documents)
        {
            _ = options.AddDocument(document.Id, document.Title);
        }
    }

    internal ApiCatalogueDocumentResult Project(ApiCatalogueDocumentResult result)
    {
        try
        {
            var service = JsonNode.Parse(result.Bytes!)!;
            var paths = new JsonObject();
            var scopes = new JsonObject { ["openid"] = "Sign in" };
            if (!admin)
            {
                scopes["organization"] = "Select one organization";
            }

            if (service["paths"] is not JsonObject published)
            {
                return ApiCatalogueDocumentResult.Unavailable();
            }

            foreach (var (path, item) in published)
            {
                var operations = new JsonObject();
                foreach (var (method, value) in item!.AsObject().Where(static pair => ApiCatalogueDocumentValidator.OperationNames.Contains(pair.Key)))
                {
                    var copy = value!.DeepClone();
                    copy["security"] = new JsonArray(new JsonObject { [Scheme] = new JsonArray(scopes.Select(s => JsonValue.Create(s.Key)).ToArray()) });
                    operations[method] = copy;
                }

                if (operations.Count == 0)
                {
                    return ApiCatalogueDocumentResult.Unavailable();
                }

                paths[path] = operations;
            }

            var schemas = new JsonObject();
            if (paths.Count == 0 || !CopyReferences(paths, service["components"]?["schemas"], schemas))
            {
                return ApiCatalogueDocumentResult.Unavailable();
            }

            var document = new JsonObject
            {
                ["openapi"] = service["openapi"]?.DeepClone(),
                ["info"] = service["info"]?.DeepClone(),
                ["x-teck-document-id"] = service["x-teck-document-id"]?.DeepClone(),
                ["paths"] = paths,
                ["components"] = new JsonObject
                {
                    ["schemas"] = schemas,
                    ["securitySchemes"] = new JsonObject { [Scheme] = Authorization(scopes) },
                },
            };
            return ApiCatalogueDocumentResult.Found(JsonSerializer.SerializeToUtf8Bytes(document), result.IsStale);
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or ArgumentException)
        {
            return ApiCatalogueDocumentResult.Unavailable();
        }
    }

    private static bool CopyReferences(JsonObject paths, JsonNode? source, JsonObject schemas)
    {
        // Traverse only reachable local schemas and visit recursive references once.
        var pending = new Queue<JsonNode?>();
        pending.Enqueue(paths);
        while (pending.TryDequeue(out var node))
        {
            if (node is JsonArray array)
            {
                foreach (var item in array)
                {
                    pending.Enqueue(item);
                }
            }
            else if (node is JsonObject obj)
            {
                foreach (var (key, value) in obj)
                {
                    if (string.Equals(key, "$ref", StringComparison.Ordinal))
                    {
                        if (value?.GetValue<string>() is not { } reference || !reference.StartsWith(SchemaPrefix, StringComparison.Ordinal)
                            || source?[reference[SchemaPrefix.Length..]] is not { } schema)
                        {
                            return false;
                        }

                        if (schemas.TryAdd(reference[SchemaPrefix.Length..], schema.DeepClone()))
                        {
                            pending.Enqueue(schema);
                        }
                    }
                    else
                    {
                        pending.Enqueue(value);
                    }
                }
            }
        }

        return true;
    }

    private JsonObject Authorization(JsonObject scopes)
    {
        var realm = admin ? identity.AdminBoundary : identity.CustomerBoundary;
        var endpoint = realm.Issuer.AbsoluteUri.TrimEnd('/') + "/protocol/openid-connect/";
        return new JsonObject
        {
            ["type"] = "oauth2",
            ["flows"] = new JsonObject
            {
                ["authorizationCode"] = new JsonObject
                {
                    ["authorizationUrl"] = endpoint + "auth",
                    ["tokenUrl"] = endpoint + "token",
                    ["scopes"] = scopes,
                },
            },
        };
    }
}
