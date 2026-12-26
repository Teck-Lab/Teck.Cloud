using System.Text.Json.Nodes;

namespace Teck.Cloud.AppHost;

/// <summary>Composes the single local realm shared by Aspire, KIND and the Orders integration tests.</summary>
internal static class LocalIdentityRealm
{
    internal const string FileName = "teck-local-realm.json";
    private const string OrdersClient = "commerce-orders-http";

    internal static string Create(string identityDirectory)
    {
        var realm = Read(Path.Combine(identityDirectory, "Realms", FileName));
        var settings = OrdersSettings(Path.Combine(identityDirectory, "Authorization"));
        var roles = (realm["roles"] ??= new JsonObject()).AsObject();
        var realmRoles = (roles["realm"] ??= new JsonArray()).AsArray();
        var clientRoles = (roles["client"] ??= new JsonObject()).AsObject();
        var ordersRoles = new JsonArray();
        clientRoles[OrdersClient] = ordersRoles;

        // UMA policies evaluate realm roles. The API also requires the corresponding resource role.
        foreach (var policy in settings["policies"]!.AsArray().Where(p => string.Equals(p!["type"]!.GetValue<string>(), "role", StringComparison.Ordinal)))
        {
            foreach (var role in JsonNode.Parse(policy!["config"]!["roles"]!.GetValue<string>())!.AsArray())
            {
                var name = role!["id"]!.GetValue<string>();
                realmRoles.Add(new JsonObject { ["name"] = name });
                ordersRoles.Add(new JsonObject { ["name"] = name });
            }
        }

        realm["clients"]!.AsArray().Add(new JsonObject
        {
            ["clientId"] = OrdersClient,
            ["enabled"] = true,
            ["protocol"] = "openid-connect",
            ["publicClient"] = false,
            ["standardFlowEnabled"] = false,
            ["directAccessGrantsEnabled"] = false,
            ["serviceAccountsEnabled"] = true,
            ["authorizationServicesEnabled"] = true,
            ["fullScopeAllowed"] = false,
            ["authorizationSettings"] = settings,
        });
        return realm.ToJsonString();
    }

    private static JsonObject OrdersSettings(string directory)
    {
        var customer = Read(Path.Combine(directory, "orders-customer.json"));
        var admin = Read(Path.Combine(directory, "orders-admin.json"));

        // Both edges use the same resource server locally and share the read scope.
        foreach (var section in new[] { "resources", "scopes", "policies" })
        {
            var entries = customer[section]!.AsArray();
            foreach (var entry in admin[section]!.AsArray().Where(item => !entries.Any(existing => JsonNode.DeepEquals(existing, item))))
            {
                entries.Add(entry!.DeepClone());
            }
        }

        return customer;
    }

    private static JsonObject Read(string path) => JsonNode.Parse(File.ReadAllText(path))!.AsObject();
}
