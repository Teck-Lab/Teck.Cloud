using System.Globalization;
using System.Security.Cryptography;
using Npgsql;
using Standard.Licensing.Security.Cryptography;

namespace Teck.Cloud.AppHost.Commerce;

internal sealed class RunSettings(string directory, string advertised, bool omitTrust, bool interactive = false, bool requireMfa = true, Preview? preview = null)
{
    internal const string CustomerRealm = "commerce-customer";
    internal const string AdminRealm = "commerce-admin";
    internal const string Account = "acct_commerce_fixture";
    internal const string OrdersMessagingSchema = "orders_messaging";
    private const string Transport = "IsolatedDevelopment";
    private const string Token = "/protocol/openid-connect/token";
    private readonly Dictionary<string, string> _secrets = interactive ? [with(StringComparer.Ordinal)] : InitialSecrets();
    private readonly Dictionary<string, Dictionary<string, string>> _settings = [with(StringComparer.Ordinal)];
    private readonly Dictionary<string, int> _ports = [with(StringComparer.Ordinal)];

    internal bool Interactive => interactive;

    internal string Issuer => preview?.Identity ?? Keycloak;

    internal string BrowserPayment => preview?.Origin("store") ?? Payment;

    internal bool RequireMfa => !interactive || requireMfa || preview is { IsManagedWarp: false };

    internal string Ca => Path.Combine(directory, "ca.crt");

    internal string Keycloak => Origin("keycloak", "https");

    internal string Broker => string.Create(CultureInfo.InvariantCulture, $"amqp://commerce:{Secret("rabbitmq")}@127.0.0.1:{_ports["rabbitmq"]}");

    internal string Payment { get; set; } = string.Empty;

    internal string Control { get; set; } = string.Empty;

    internal Dictionary<string, Guid> Tenants { get; } = [with(StringComparer.Ordinal)];

    internal Dictionary<string, Guid> Placements { get; } = new(StringComparer.Ordinal) { ["shared"] = Guid.NewGuid(), ["dedicated"] = Guid.NewGuid() };

    internal string BrowserOrigin(string resource) => preview?.Origin(resource) ?? Origin(resource, resource.EndsWith("-gateway", StringComparison.Ordinal) ? "https" : "http");

    internal string Secret(string name)
    {
        if (!_secrets.TryGetValue(name, out var value))
        {
            value = RandomNumberGenerator.GetHexString(48);
            _secrets.Add(name, value);
        }

        return value;
    }

    internal string Origin(string name, string endpoint = "http") =>
        (string.Equals(endpoint, "https", StringComparison.Ordinal) ? "https" : "http") + "://127.0.0.1:" + _ports[name + endpoint].ToString(CultureInfo.InvariantCulture);

    internal string ServiceDatabase(string service, bool migrate = false)
    {
        var role = service + (migrate ? "_migrator" : "_user");
        return new NpgsqlConnectionStringBuilder
        {
            Host = "127.0.0.1",
            Port = _ports["database"],
            Database = service,
            Username = role,
            Password = Secret(role),
            SslMode = SslMode.Disable,
            Timeout = 5,
            CommandTimeout = 10,
        }.ConnectionString;
    }

    internal string Database(string database, string target = "database", bool reader = false) => new NpgsqlConnectionStringBuilder
    {
        Host = "127.0.0.1",
        Port = _ports[target],
        Database = database,
        Username = reader ? "marker" : "postgres",
        Password = reader ? Secret("marker") : DatabaseSecret(target),
        SslMode = string.Equals(target, "database", StringComparison.Ordinal) ? SslMode.Disable : SslMode.VerifyFull,
        RootCertificate = string.Equals(target, "database", StringComparison.Ordinal) ? null : Ca,
        Timeout = 5,
        CommandTimeout = 10,
    }.ConnectionString;

    internal void Attach(IDistributedApplicationBuilder builder)
    {
        foreach (var resource in builder.Resources.OfType<IResourceWithEnvironment>())
        {
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            _settings.Add(resource.Name, values);
            _ = builder.CreateResourceBuilder(resource).WithEnvironment(context =>
            {
                foreach (var pair in values)
                {
                    context.EnvironmentVariables[pair.Key] = pair.Value;
                }
            });
        }

        _settings["database"]["POSTGRES_PASSWORD"] = Secret("database");
        if (preview is not null)
        {
            _settings["keycloak"]["KC_HOSTNAME"] = preview.Identity;
            _settings["keycloak"]["KC_PROXY_HEADERS"] = "xforwarded";
            foreach (var app in new[] { "admin", "storefront" })
            {
                _settings[app]["TECK_PREVIEW_HOST"] = new Uri(preview.Origin(app)).Host;
            }
        }

        _settings["keycloak"]["KC_DB_PASSWORD"] = Secret("database");
        _settings["keycloak"]["KC_BOOTSTRAP_ADMIN_PASSWORD"] = Secret("bootstrap");
        _settings["rabbitmq"]["RABBITMQ_DEFAULT_PASS"] = Secret("rabbitmq");
        if (!interactive)
        {
            AttachRedis();
        }

        foreach (var node in new[] { "shared", "dedicated", "standby" })
        {
            _settings[node]["POSTGRES_PASSWORD"] = DatabaseSecret(node);
            _settings[node]["MARKER_PASSWORD"] = Secret("marker");
            _settings[node]["REPLICATION_PASSWORD"] = Secret("replication");
        }
    }

    internal void Resolve(Func<string, string, int> port)
    {
        string[] dependencies = interactive
            ? ["database", "shared", "dedicated", "standby", "rabbitmq"]
            : ["database", "shared", "dedicated", "standby", "rabbitmq", "sentinel-1", "sentinel-2", "sentinel-3"];
        foreach (var name in dependencies)
        {
            _ports[name] = port(name, "tcp");
        }

        foreach (var name in new[] { "storefront", "admin", "orders" })
        {
            _ports[name + "http"] = port(name, "http");
        }

        foreach (var name in new[] { "customer-gateway", "admin-gateway", "keycloak" })
        {
            _ports[name + "https"] = port(name, "https");
        }

        _ports["ordersgrpc"] = port("orders", "grpc");
        _ports["licensinggrpc"] = port("licensing", "grpc");
    }

    internal void Configure()
    {
        var orders = _settings["orders"];
        var licensing = _settings["licensing"];
        var nodes = interactive ? null : string.Join(',', Enumerable.Range(1, 3).Select(i => string.Create(CultureInfo.InvariantCulture, $"{advertised}:{_ports["sentinel-" + i.ToString(CultureInfo.InvariantCulture)]}")));
        foreach (var service in new[] { orders, licensing })
        {
            if (nodes is not null)
            {
                service["ConnectionStrings__redis"] = nodes + ",serviceName=teck,password=" + Secret("redis") + ",sentinelPassword=" + Secret("redis") + ",abortConnect=false";
            }

            service["ConnectionStrings__rabbitmq"] = Broker;
            var prefix = service == orders ? "CommerceOrders__Identity__" : "Commerce__Identity__";
            Identity(service, prefix, CustomerRealm);
            service[prefix + "CustomerIssuer"] = Issuer + "/realms/" + CustomerRealm;
            service[prefix + "AdminServerUrl"] = Issuer;
            service[prefix + "AdminRealm"] = AdminRealm;
            service[prefix + "AdminIssuer"] = Issuer + "/realms/" + AdminRealm;
            service["Authentication__Authority"] = Issuer + "/realms/" + (service == orders ? CustomerRealm : AdminRealm);
        }

        ConfigureOrders(orders);
        ConfigureLicensing(licensing);
        if (interactive)
        {
            _settings["orders-migrate"]["ConnectionStrings__orders"] = ServiceDatabase("orders", migrate: true);
            _settings["orders-migrate"]["CommerceOrders__MessagingSchema"] = OrdersMessagingSchema;
            _settings["licensing-migrate"]["ConnectionStrings__LicensingWrite"] = ServiceDatabase("licensing", migrate: true);
        }

        ConfigureEdge("storefront", "customer-gateway", CustomerRealm);
        ConfigureEdge("admin", "admin-gateway", AdminRealm);
    }

    internal void UseSandbox(Dictionary<string, string> billing, string returnUrl)
    {
        if (!interactive)
        {
            throw new InvalidOperationException("Stripe sandbox is for interactive development only.");
        }

        billing["SuccessUrl"] = returnUrl;
        billing["CancelUrl"] = returnUrl;
        foreach (var (name, value) in billing)
        {
            _settings["orders"]["CommerceOrders__Stripe__" + name] = value;
        }

        _settings["storefront"]["CHECKOUT_ORIGIN"] = billing["CheckoutOrigin"];
    }

    private static Dictionary<string, string> InitialSecrets()
    {
        var secrets = new Dictionary<string, string>(StringComparer.Ordinal);
        SeedEnvironmentSecret(secrets, "control", "COMMERCE_E2E_CONTROL_TOKEN");
        SeedEnvironmentSecret(secrets, "user", "COMMERCE_E2E_USER_PASSWORD");
        return secrets;
    }

    private static void SeedEnvironmentSecret(Dictionary<string, string> secrets, string name, string variable)
    {
        var value = Environment.GetEnvironmentVariable(variable);
        if (!string.IsNullOrEmpty(value))
        {
            secrets[name] = value;
        }
    }

    private void AttachRedis()
    {
        foreach (var node in new[] { "redis-primary", "redis-replica", "sentinel-1", "sentinel-2", "sentinel-3" })
        {
            _settings[node]["REDIS_PASSWORD"] = Secret("redis");
            _settings[node]["REDIS_ADVERTISED_HOST"] = advertised;
        }
    }

    private string DatabaseSecret(string target) => Secret(string.Equals(target, "standby", StringComparison.Ordinal) ? "dedicated" : target);

    private void Identity(Dictionary<string, string> service, string prefix, string realm)
    {
        service["ASPNETCORE_ENVIRONMENT"] = "Development";
        service["DOTNET_ENVIRONMENT"] = "Development";
        if (!interactive || preview is not null)
        {
            service["SSL_CERT_FILE"] = Ca;
        }

        service["Commerce__ServiceTransport"] = Transport;
        service[prefix + "ServerUrl"] = Issuer;
        service[prefix + "Realm"] = realm;
        service[prefix + "PublicIssuer"] = Issuer + "/realms/" + realm;
        service[prefix + "Transport"] = Transport;
    }

    private void ConfigureOrders(Dictionary<string, string> env)
    {
        env["ConnectionStrings__orders"] = ServiceDatabase("orders");
        env["ConnectionStrings__orders-read"] = ServiceDatabase("orders");
        env["CommerceOrders__Redis__Standalone"] = "false";
        env["CommerceOrders__MessagingSchema"] = OrdersMessagingSchema;
        env["CommerceOrders__Cursor__SigningKey"] = Secret("cursor");
        env["CommerceOrders__Listen__HttpUrl"] = Origin("orders");
        env["CommerceOrders__Listen__GrpcUrl"] = Origin("orders", "grpc");
        env["CommerceOrders__Identity__Audience"] = "commerce-orders-http";
        env["CommerceOrders__Identity__TenantReaderClientId"] = "tenant-reader";
        env["CommerceOrders__Identity__TenantReaderClientSecret"] = Secret("tenant-reader");
        env["CommerceOrders__Identity__InternalClientIds__0"] = "commerce-licensing-workload";
        env["CommerceOrders__Licensing__GrpcAddress"] = Origin("licensing", "grpc");
        env["CommerceOrders__Workload__TokenEndpoint"] = Issuer + "/realms/" + AdminRealm + Token;
        env["CommerceOrders__Workload__ClientId"] = "commerce-orders-workload";
        env["CommerceOrders__Workload__ClientSecret"] = Secret("commerce-orders-workload");
        env["CommerceOrders__Workload__Transport"] = Transport;
        env["CommerceOrders__Probe__ScanIntervalSeconds"] = "2";
        env["CommerceOrders__Probe__RetrySeconds"] = "5";
        env["CommerceOrders__ProviderWork__ScanIntervalSeconds"] = "1";
        env["CommerceOrders__Stripe__ApiBaseUrl"] = Payment;
        env["CommerceOrders__Stripe__CheckoutOrigin"] = BrowserPayment;
        env["CommerceOrders__Stripe__SecretKey"] = "sk_test_" + Secret("stripe");
        env["CommerceOrders__Stripe__WebhookSecret"] = "whsec_" + Secret("webhook");
        env["CommerceOrders__Stripe__AccountId"] = Account;
        env["CommerceOrders__Stripe__Mode"] = "test";
        env["CommerceOrders__Stripe__WebhookToleranceSeconds"] = "300";
        env["CommerceOrders__Stripe__SuccessUrl"] = Payment + "/return/{orderId}";
        env["CommerceOrders__Stripe__CancelUrl"] = Payment + "/cancel/{orderId}";
        ConfigureCatalog(env);
    }

    private void ConfigureCatalog(Dictionary<string, string> env)
    {
        env["CommerceOrders__Catalog__Currency"] = "USD";
        foreach (var tier in new[] { "shared", "dedicated" })
        {
            var index = string.Equals(tier, "shared", StringComparison.Ordinal) ? "0" : "1";
            var offer = "CommerceOrders__Catalog__Offers__" + index + "__";
            var placement = "CommerceOrders__Placements__" + index + "__";
            var id = "postgres-" + tier + "-monthly";
            env[offer + "OfferId"] = id;
            env[offer + "ProductFamilyId"] = "postgresql";
            env[offer + "Tier"] = tier;
            env[offer + "DisplayName"] = "PostgreSQL " + tier + " monthly";
            env[offer + "AmountMinor"] = string.Equals(tier, "shared", StringComparison.Ordinal) ? "1000" : "3000";
            env["CommerceOrders__Stripe__PriceIds__" + id] = "price_" + tier + "_fixture";
            env[placement + "PlacementId"] = Placements[tier].ToString("D");
            env[placement + "Tier"] = tier;
            env[placement + "PrimarySecretReference"] = "commerce-placement-" + tier;
            env["ConnectionStrings__commerce-placement-" + tier] = Database("placement", tier, reader: true);
        }

        env["CommerceOrders__Catalog__Offers__1__AddOns__0__Code"] = "replicaReadAccess";
        env["CommerceOrders__Catalog__Offers__1__AddOns__0__DisplayName"] = "Read replica access";
        env["CommerceOrders__Catalog__Offers__1__AddOns__0__AmountMinor"] = "500";
        env["CommerceOrders__Stripe__PriceIds__replicaReadAccess"] = "price_replica_fixture";
        env["CommerceOrders__Placements__1__DedicatedTenantId"] = Tenants["dedicated"].ToString("D");
        env["CommerceOrders__Placements__1__ReplicaSecretReference"] = "commerce-placement-dedicated-replica";
        env["ConnectionStrings__commerce-placement-dedicated-replica"] = Database("placement", "standby", reader: true);
    }

    private void ConfigureLicensing(Dictionary<string, string> env)
    {
        if (omitTrust)
        {
            env["SSL_CERT_FILE"] = "/etc/ssl/certs/ca-certificates.crt";
        }

        env["ConnectionStrings__LicensingWrite"] = ServiceDatabase("licensing");
        env["ConnectionStrings__LicensingRead"] = ServiceDatabase("licensing");
        env["CommerceLicensing__Grpc__ListenUrl"] = Origin("licensing", "grpc");
        env["CommerceLicensing__Grpc__CleartextHttp2"] = "true";
        env["CommerceLicensing__Redis__Standalone"] = "false";
        var pair = KeyGenerator.Create().GenerateKeyPair();
        env["CommerceLicensing__ActiveKeyId"] = "K1";
        env["CommerceLicensing__KeyRing__0__KeyId"] = "K1";
        env["CommerceLicensing__KeyRing__0__PublicKey"] = pair.ToPublicKeyString();
        env["CommerceLicensing__KeyRing__0__PrivateKey"] = pair.ToEncryptedPrivateKeyString(Secret("key"));
        env["CommerceLicensing__KeyRing__0__PassPhrase"] = Secret("key");
        env["CommerceOrders__GrpcAddress"] = Origin("orders", "grpc");
        env["Commerce__Identity__TokenEndpoint"] = Issuer + "/realms/" + AdminRealm + Token;
        env["Commerce__Identity__ClientId"] = "commerce-licensing-workload";
        env["Commerce__Identity__ClientSecret"] = Secret("commerce-licensing-workload");
        env["Commerce__Identity__InternalClientIds__0"] = "commerce-orders-workload";
        env["Commerce__Identity__TenantReaderSecret"] = Secret("tenant-reader");
    }

    private void ConfigureEdge(string name, string gateway, string realm)
    {
        var client = "commerce-" + gateway;
        var edge = _settings[gateway];
        Identity(edge, "Commerce__Identity__", realm);
        if (interactive)
        {
            edge["Commerce__ApiCatalog__Enabled"] = "true";
            edge["Commerce__ApiCatalog__Trust__Fingerprint"] = "local-commerce-loopback";
            if (!RequireMfa && string.Equals(name, "admin", StringComparison.Ordinal))
            {
                edge["Commerce__Identity__LocalPasswordSignIn"] = "true";
            }
        }

        if (preview is { IsManagedWarp: true } && string.Equals(name, "admin", StringComparison.Ordinal))
        {
            edge["Commerce__Identity__IsolatedPreview"] = "true";
        }

        edge["ASPNETCORE_URLS"] = Origin(gateway, "https");
        if (!interactive)
        {
            edge["ASPNETCORE_Kestrel__Certificates__Default__Path"] = Path.Combine(directory, "gateway", "server.crt");
            edge["ASPNETCORE_Kestrel__Certificates__Default__KeyPath"] = Path.Combine(directory, "gateway", "server.key");
        }

        edge["Commerce__Orders__HttpAddress"] = Origin("orders");
        edge["Commerce__Identity__TokenEndpoint"] = Issuer + "/realms/" + realm + Token;
        edge["Commerce__Identity__ClientId"] = client;
        edge["Commerce__Identity__ClientSecret"] = Secret(client);
        edge["Commerce__Identity__Audience"] = client;
        var auth = name + "_auth";
        foreach (var executable in new[] { name, name + "-migrate", name + "-repeat" })
        {
            if (!_settings.TryGetValue(executable, out var app))
            {
                continue;
            }

            app["BETTER_AUTH_URL"] = BrowserOrigin(name);
            app["BETTER_AUTH_SECRET"] = Secret(auth + "-session");
            app["AUTH_DATABASE_URL"] = string.Create(CultureInfo.InvariantCulture, $"postgresql://{auth}:{Secret(auth)}@127.0.0.1:{_ports["database"]}/{auth}");
            app["KEYCLOAK_ISSUER"] = Issuer + "/realms/" + realm;
            app["KEYCLOAK_CLIENT_ID"] = name;
            app["KEYCLOAK_CLIENT_SECRET"] = Secret(name);
            app["COMMERCE_GATEWAY_URL"] = Origin(gateway, "https");
            app["NODE_EXTRA_CA_CERTS"] = interactive && preview is null ? Path.Combine(directory, "keycloak", "server.crt") : Ca;
            if (!interactive)
            {
                app["NODE_ENV"] = "production";
            }

            app["NEXT_TELEMETRY_DISABLED"] = "1";
            if (string.Equals(name, "storefront", StringComparison.Ordinal))
            {
                app["CHECKOUT_ORIGIN"] = BrowserPayment;
            }
        }
    }
}
