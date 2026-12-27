using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Teck.Cloud.AppHost.Commerce;

internal static class Realms
{
    private const string OrdersHttp = "commerce-orders-http";
    private const string OrdersGrpc = "commerce-orders-grpc";
    private const string LicensingGrpc = "commerce-licensing-grpc";
    private const string CustomerEdge = "commerce-customer-gateway";
    private const string AdminEdge = "commerce-admin-gateway";
    private const string OrdersWorkload = "commerce-orders-workload";
    private const string LicensingWorkload = "commerce-licensing-workload";
    private const string Token = "/protocol/openid-connect/token";
    private static readonly string[] Staff = ["CommerceOrdersRead", "CommerceOrdersDecide", "CommercePlacementRecord"];
    private static readonly string[] Customer = ["commerce.customer"];

    internal static void Write(string directory, RunSettings run)
    {
        var folder = Directory.CreateDirectory(Path.Combine(directory, "realms")).FullName;
        var template = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Identity", "realm.json"));
        foreach (var realm in new[] { RunSettings.CustomerRealm, RunSettings.AdminRealm })
        {
            var admin = string.Equals(realm, RunSettings.AdminRealm, StringComparison.Ordinal);
            var model = JsonNode.Parse(template)!.AsObject();
            model["realm"] = realm;
            var reader = model["clients"]!.AsArray().Single(c => string.Equals(c!["clientId"]!.GetValue<string>(), "tenant-reader", StringComparison.Ordinal))!.DeepClone();
            reader["secret"] = run.Secret("tenant-reader");
            model["clients"] = admin ? [] : new JsonArray(reader);
            if (admin)
            {
                model["users"] = new JsonArray();
                model["clientScopeMappings"] = new JsonObject();
            }
            else
            {
                // The template's sole explicit flow ID is a database key, not realm-local.
                foreach (var flow in model["authenticationFlows"]!.AsArray())
                {
                    _ = flow!.AsObject().Remove("id");
                }
            }

            var roles = admin ? Staff : Customer;
            model["roles"] = new JsonObject { ["realm"] = RoleList(roles), ["client"] = new JsonObject() };
            var edge = admin ? AdminEdge : CustomerEdge;
            var name = admin ? "admin" : "storefront";
            AddOrdersResourceServer(model, run, admin);
            var exchange = AddClient(model, run, edge, OrdersHttp);
            exchange["attributes"]!["standard.token.exchange.enabled"] = "true";
            if (!admin)
            {
                exchange["defaultClientScopes"]!.AsArray().Add("organization");
            }

            AddInteractiveClients(model, run, name, admin, edge, roles);
            Scope(model, OrdersHttp, edge, roles);
            model["scopeMappings"] = JsonSerializer.SerializeToNode(new[] { new { client = edge, roles } });
            File.WriteAllText(Path.Combine(folder, realm + "-realm.json"), model.ToJsonString());
        }
    }

    internal static async Task ProvisionAsync(RunSettings run, CancellationToken token)
    {
        using var handler = new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false };
        using var http = new HttpClient(handler) { BaseAddress = new Uri(run.Keycloak) };
        using var grant = new FormUrlEncodedContent(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["grant_type"] = "password",
            ["client_id"] = "admin-cli",
            ["username"] = "admin",
            ["password"] = run.Secret("bootstrap"),
        });
        http.DefaultRequestHeaders.Authorization = await GrantAsync(http, "master", grant, token).ConfigureAwait(false);
        await RedirectAsync(http, RunSettings.CustomerRealm, "storefront", run.BrowserOrigin("storefront") + "/api/auth/callback/keycloak", direct: false, token).ConfigureAwait(false);
        await RedirectAsync(http, RunSettings.AdminRealm, "admin", run.BrowserOrigin("admin") + "/api/auth/callback/keycloak", direct: false, token).ConfigureAwait(false);
        if (run.RequireMfa)
        {
            await RedirectAsync(http, RunSettings.AdminRealm, "admin-enrollment", run.Control + "/enrolled", direct: false, token).ConfigureAwait(false);
        }

        if (run.Interactive)
        {
            await RedirectAsync(http, RunSettings.CustomerRealm, "storefront-scalar", run.BrowserOrigin("customer-gateway") + "/scalar/", direct: false, token).ConfigureAwait(false);
            await RedirectAsync(http, RunSettings.AdminRealm, "admin-scalar", run.BrowserOrigin("admin-gateway") + "/scalar/", direct: false, token).ConfigureAwait(false);
        }

        const string root = "/admin/realms/" + RunSettings.CustomerRealm + "/";
        foreach (var tier in run.Placements.Keys)
        {
            using var created = await http.PostAsJsonAsync(root + "organizations", new { name = tier, alias = tier, enabled = true }, token).ConfigureAwait(false);
            _ = created.EnsureSuccessStatusCode();
            var organizations = await http.GetFromJsonAsync<JsonElement>(root + "organizations", token).ConfigureAwait(false);
            var tenant = organizations.EnumerateArray().Single(org => org.GetProperty("alias").GetString()!.Equals(tier, StringComparison.Ordinal)).GetProperty("id").GetGuid();
            run.Tenants.Add(tier, tenant);
            foreach (var name in run.Interactive ? new[] { tier, tier + "-peer", "multi" } : [tier, tier + "-peer"])
            {
                var users = await http.GetFromJsonAsync<JsonElement>(root + "users?exact=true&username=" + name, token).ConfigureAwait(false);
                using var member = await http.PostAsJsonAsync(root + "organizations/" + tenant.ToString("D") + "/members", users[0].GetProperty("id").GetString(), token).ConfigureAwait(false);
                _ = member.EnsureSuccessStatusCode();
            }
        }
    }

    internal static async Task RequirePasswordDenialAsync(RunSettings run, CancellationToken token)
    {
        using var handler = new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false };
        using var http = new HttpClient(handler) { BaseAddress = new Uri(run.Keycloak) };
        using var bootstrap = new FormUrlEncodedContent(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["grant_type"] = "password",
            ["client_id"] = "admin-cli",
            ["username"] = "admin",
            ["password"] = run.Secret("bootstrap"),
        });
        http.DefaultRequestHeaders.Authorization = await GrantAsync(http, "master", bootstrap, token).ConfigureAwait(false);
        var callback = run.BrowserOrigin("admin") + "/api/auth/callback/keycloak";
        await RedirectAsync(http, RunSettings.AdminRealm, "admin", callback, direct: true, token).ConfigureAwait(false);
        using var probe = new HttpClient(handler, disposeHandler: false) { BaseAddress = new Uri(run.Keycloak) };
        using var grant = new FormUrlEncodedContent(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["grant_type"] = "password",
            ["client_id"] = "admin",
            ["client_secret"] = run.Secret("admin"),
            ["username"] = "password-only",
            ["password"] = run.Secret("user"),
            ["scope"] = "openid profile email",
        });
        probe.DefaultRequestHeaders.Authorization = await GrantAsync(probe, RunSettings.AdminRealm, grant, token).ConfigureAwait(false);
        await RedirectAsync(http, RunSettings.AdminRealm, "admin", callback, direct: false, token).ConfigureAwait(false);
        var path = run.Origin("admin-gateway", "https") + "/v1/admin/commerce/tenants/" + run.Tenants["shared"].ToString("D") + "/orders";
        using var response = await probe.GetAsync(new Uri(path), token).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.Forbidden)
        {
            throw new InvalidOperationException("Password-only staff assurance did not produce the required denial.");
        }
    }

    private static void AddInteractiveClients(JsonObject model, RunSettings run, string name, bool admin, string edge, string[] roles)
    {
        var app = AddClient(model, run, name, edge, browser: true);
        if (admin)
        {
            AddStaff(model, run, app);
        }
        else
        {
            if (run.Interactive)
            {
                AddUser(model, run, "multi", CustomerEdge, Customer);
            }

            app["optionalClientScopes"] = new JsonArray("organization");
            foreach (var tier in run.Placements.Keys)
            {
                AddUser(model, run, tier, CustomerEdge, Customer);
                AddUser(model, run, tier + "-peer", CustomerEdge, Customer);
            }
        }

        // Separate scope maps prevent Keycloak's roles resolver from leaking the Orders audience at ingress.
        Scope(model, edge, name, roles);
        if (run.Interactive)
        {
            var scalarId = name + "-scalar";
            var scalar = AddClient(model, run, scalarId, edge, browser: true);
            scalar["publicClient"] = true;
            _ = scalar.Remove("secret");
            if (admin)
            {
                ConfigureStaffLogin(run, scalar);
            }
            else
            {
                scalar["optionalClientScopes"] = new JsonArray("organization");
            }

            model["clientScopeMappings"]![edge]!.AsArray().Add(JsonSerializer.SerializeToNode(new { client = scalarId, roles }));
        }
    }

    private static void AddOrdersResourceServer(JsonObject model, RunSettings run, bool admin)
    {
        var orders = AddClient(model, run, OrdersHttp);
        orders["serviceAccountsEnabled"] = true;
        orders["authorizationServicesEnabled"] = true;
        orders["authorizationSettings"] = JsonNode.Parse(File.ReadAllText(Path.Combine(
            AppContext.BaseDirectory, "Identity", "Authorization", admin ? "orders-admin.json" : "orders-customer.json")));
    }

    private static JsonObject AddClient(JsonObject model, RunSettings run, string id, string? audience = null, bool browser = false)
    {
        var client = new JsonObject
        {
            ["clientId"] = id,
            ["enabled"] = true,
            ["protocol"] = "openid-connect",
            ["publicClient"] = false,
            ["secret"] = run.Secret(id),
            ["standardFlowEnabled"] = browser,
            ["directAccessGrantsEnabled"] = false,
            ["fullScopeAllowed"] = false,
            ["defaultClientScopes"] = new JsonArray("basic", "profile", "email", "roles", "acr"),
            ["attributes"] = browser ? new JsonObject { ["pkce.code.challenge.method"] = "S256" } : [],
        };
        if (audience is not null)
        {
            client["protocolMappers"] = new JsonArray(new JsonObject
            {
                ["name"] = "target",
                ["protocol"] = "openid-connect",
                ["protocolMapper"] = "oidc-audience-mapper",
                ["config"] = new JsonObject { ["included.client.audience"] = audience, ["access.token.claim"] = "true" },
            });
        }

        model["clients"]!.AsArray().Add(client);
        return client;
    }

    private static void ConfigureStaffLogin(RunSettings run, JsonObject client)
    {
        if (run.RequireMfa)
        {
            client["attributes"]!["minimum.acr.value"] = "2";
            client["authenticationFlowBindingOverrides"] = new JsonObject { ["browser"] = "teck-admin-step-up" };
        }
    }

    private static void AddStaff(JsonObject model, RunSettings run, JsonObject client)
    {
        ConfigureStaffLogin(run, client);
        if (run.RequireMfa)
        {
            var enrollment = AddClient(model, run, "admin-enrollment", browser: true);
            enrollment["publicClient"] = true;
            _ = enrollment.Remove("secret");
        }

        _ = AddClient(model, run, OrdersGrpc);
        _ = AddClient(model, run, LicensingGrpc);
        Workload(model, run, OrdersWorkload, LicensingGrpc, ["CommerceLicenseRead", "CommerceLicenseVerify"]);
        Workload(model, run, LicensingWorkload, OrdersGrpc, ["CommerceEntitlementCheck"]);
        AddUser(model, run, "password-only", AdminEdge, Staff);
        foreach (var tier in run.Placements.Keys)
        {
            AddUser(model, run, tier + "-staff", AdminEdge, Staff, enroll: run.RequireMfa);
            AddUser(model, run, tier + "-reader", AdminEdge, [Staff[0]], enroll: run.RequireMfa);
        }
    }

    private static void Workload(JsonObject model, RunSettings run, string id, string audience, string[] roles)
    {
        AddClient(model, run, id, audience)["serviceAccountsEnabled"] = true;
        Scope(model, audience, id, roles);
        model["users"]!.AsArray().Add(new JsonObject
        {
            ["username"] = "service-account-" + id,
            ["enabled"] = true,
            ["serviceAccountClientId"] = id,
            ["clientRoles"] = new JsonObject { [audience] = JsonSerializer.SerializeToNode(roles) },
        });
    }

    private static void AddUser(JsonObject model, RunSettings run, string name, string edge, string[] roles, bool enroll = false)
    {
        model["users"]!.AsArray().Add(new JsonObject
        {
            ["username"] = name,
            ["enabled"] = true,
            ["emailVerified"] = true,
            ["email"] = name + "@commerce.test",
            ["firstName"] = "Commerce",
            ["lastName"] = name,
            ["credentials"] = new JsonArray(new JsonObject { ["type"] = "password", ["value"] = run.Secret("user"), ["temporary"] = false }),
            ["requiredActions"] = enroll ? new JsonArray("CONFIGURE_TOTP") : [],
            ["realmRoles"] = JsonSerializer.SerializeToNode(roles),
            ["clientRoles"] = new JsonObject { [edge] = JsonSerializer.SerializeToNode(roles), [OrdersHttp] = JsonSerializer.SerializeToNode(roles) },
        });
    }

    private static JsonNode RoleList(string[] roles) => JsonSerializer.SerializeToNode(roles.Select(name => new { name }))!;

    private static void Scope(JsonObject model, string resource, string client, string[] roles)
    {
        model["roles"]!["client"]![resource] = RoleList(roles);
        model["clientScopeMappings"]![resource] = JsonSerializer.SerializeToNode(new[] { new { client, roles } });
    }

    private static async Task<AuthenticationHeaderValue> GrantAsync(HttpClient client, string realm, FormUrlEncodedContent grant, CancellationToken token)
    {
        using var response = await client.PostAsync("/realms/" + realm + Token, grant, token).ConfigureAwait(false);
        _ = response.EnsureSuccessStatusCode();
        var payload = await response.Content.ReadFromJsonAsync<JsonElement>(token).ConfigureAwait(false);
        return new AuthenticationHeaderValue("Bearer", payload.GetProperty("access_token").GetString());
    }

    private static async Task RedirectAsync(HttpClient http, string realm, string name, string callback, bool direct, CancellationToken token)
    {
        var path = "/admin/realms/" + realm + "/clients";
        var clients = await http.GetFromJsonAsync<JsonElement>(path + "?clientId=" + name, token).ConfigureAwait(false);
        var id = clients.EnumerateArray().Single(item => item.GetProperty("clientId").GetString()!.Equals(name, StringComparison.Ordinal)).GetProperty("id").GetString();
        string[] webOrigins = name.EndsWith("-scalar", StringComparison.Ordinal) ? [new Uri(callback).GetLeftPart(UriPartial.Authority)] : [];
        using var updated = await http.PutAsJsonAsync($"{path}/{id}", new { redirectUris = new[] { callback }, webOrigins, directAccessGrantsEnabled = direct }, token).ConfigureAwait(false);
        _ = updated.EnsureSuccessStatusCode();
    }
}
