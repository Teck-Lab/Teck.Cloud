using Teck.Cloud.Commerce.Contracts;

namespace Commerce.TestSupport;

/// <summary>
/// Single place where the disposable fixture maps to the production host binders. Every key below
/// is one the target host actually reads; unknown arguments are never invented here.
/// </summary>
public static class CommerceTestConfiguration
{
    internal const string RealmName = "teck-local";
    internal const string TenantReaderClientId = "tenant-reader";
    internal const string IsolatedDevelopment = "IsolatedDevelopment";
    internal const string HostEnvironment = "Testing";
    internal const string OrdersMessagingSchema = "orders_messaging";

    internal const string SharedPlacementReference = "commerce-placement-shared";
    internal const string DedicatedPlacementReference = "commerce-placement-dedicated";
    internal const string DedicatedReplicaReference = "commerce-placement-dedicated-replica";
    internal const string SharedOfferId = "postgres-shared-monthly";
    internal const string DedicatedOfferId = "postgres-dedicated-monthly";
    internal const string ReplicaAddOnCode = "replicaReadAccess";
    internal const string FixtureProductFamilyId = "postgresql";
    internal const string FixtureFamilyMapVersion = "isolated-commerce-fixture-v1";
    internal const string FixtureFamilySource = "isolated-commerce-fixture";
    internal const string FixtureFamilyEffectiveFrom = "2026-01-01T00:00:00Z";
    internal const string FixtureFamilyEffectiveTo = "2026-02-01T00:00:00Z";

    /// <summary>HmacOrderCursorCodec refuses to construct without at least 32 characters.</summary>
    internal static readonly string CursorSigningKey = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));

    internal static readonly Guid SharedPlacementId = new(0x11111111, 0x1111, 0x4111, 0x81, 0x11, 0x11, 0x11, 0x11, 0x11, 0x11, 0x11);
    internal static readonly Guid DedicatedPlacementId = new(0x22222222, 0x2222, 0x4222, 0x82, 0x22, 0x22, 0x22, 0x22, 0x22, 0x22, 0x22);

    internal static string[] Orders(
        CommerceKeycloakFixture keycloak,
        CommercePostgresFixture postgres,
        CommerceRabbitMqFixture rabbit,
        CommerceRedisFixture redis,
        StripeProviderFixture stripe,
        Uri grpc,
        Uri http,
        Uri licensingGrpc,
        string? ordersReadConnection = null,
        string? runtimeConnection = null)
    {
        var args = new List<string> { Argument("environment", HostEnvironment) };
        AddOrdersDependencies(args, runtimeConnection ?? postgres.Orders.ConnectionString, rabbit, redis, ordersReadConnection);
        AddOrdersListeners(args, grpc, http);
        AddOrdersIdentity(args, keycloak);
        AddOrdersLicensing(args, keycloak, licensingGrpc);
        AddOrdersBilling(args, stripe);
        AddOrdersCatalog(args);
        AddOrdersPlacements(args, keycloak, postgres);
        return [.. args];
    }

    internal static string[] Licensing(
        CommerceKeycloakFixture keycloak,
        CommercePostgresFixture postgres,
        CommerceRabbitMqFixture rabbit,
        CommerceRedisFixture redis,
        Uri grpc,
        Uri orders,
        string activeKeyId,
        IReadOnlyList<(string Key, string Value)> keyRing,
        string? runtimeConnection = null)
    {
        var connection = runtimeConnection ?? postgres.Licensing.ConnectionString;
        var args = new List<string>
        {
            Argument("environment", HostEnvironment),
            Argument("Commerce:Transport", IsolatedDevelopment),
            Argument("ConnectionStrings:LicensingWrite", connection),
            Argument("ConnectionStrings:LicensingRead", connection),
            Argument("ConnectionStrings:rabbitmq", rabbit.Uri.ToString()),
            Argument("ConnectionStrings:redis", redis.ConnectionString),
            Argument("CommerceLicensing:Redis:Standalone", "true"),
            Argument("CommerceLicensing:Grpc:ListenUrl", grpc.ToString()),
            Argument("CommerceLicensing:Grpc:CleartextHttp2", "true"),
            Argument("CommerceLicensing:ActiveKeyId", activeKeyId),
            Argument("CommerceOrders:GrpcAddress", orders.ToString()),
            Argument("Commerce:Identity:ServerUrl", keycloak.ServerUrl.ToString()),
            Argument("Commerce:Identity:Realm", RealmName),
            Argument("Commerce:Identity:PublicIssuer", keycloak.Issuer.ToString()),
            Argument("Commerce:Identity:Transport", IsolatedDevelopment),
            Argument("Commerce:Identity:TokenEndpoint", keycloak.TokenEndpoint.ToString()),
            Argument("Commerce:Identity:ClientId", keycloak.LicensingWorkloadClientId),
            Argument("Commerce:Identity:ClientSecret", keycloak.InternalClientSecret),
            Argument("Commerce:Identity:InternalClientIds:0", keycloak.OrdersWorkloadClientId),
            Argument("Commerce:Identity:TenantReaderSecret", keycloak.TenantReaderSecret),
        };
        foreach (var (key, value) in keyRing)
        {
            args.Add(Argument(key, value));
        }

        return [.. args];
    }

    internal static string[] CustomerGateway(CommerceKeycloakFixture keycloak, Uri ordersHttp) =>
    [
        Argument("environment", HostEnvironment),
        Argument("urls", "https://127.0.0.1:0"),
        Argument("Commerce:Transport", IsolatedDevelopment),
        Argument("Commerce:Orders:HttpAddress", ordersHttp.ToString()),
        Argument("Commerce:Identity:ServerUrl", keycloak.ServerUrl.ToString()),
        Argument("Commerce:Identity:Realm", RealmName),
        Argument("Commerce:Identity:PublicIssuer", keycloak.Issuer.ToString()),
        Argument("Commerce:Identity:Transport", IsolatedDevelopment),
        Argument("Commerce:Identity:TokenEndpoint", keycloak.TokenEndpoint.ToString()),
        Argument("Commerce:Identity:ClientId", keycloak.CustomerEdgeClientId),
        Argument("Commerce:Identity:ClientSecret", keycloak.CustomerEdgeClientSecret),
        Argument("Commerce:Identity:Audience", CommerceAuth.CommerceCustomerGatewayAudience),
    ];

    internal static string[] AdminGateway(CommerceKeycloakFixture keycloak, Uri ordersHttp) =>
    [
        Argument("environment", HostEnvironment),
        Argument("urls", "https://127.0.0.1:0"),
        Argument("Commerce:Transport", IsolatedDevelopment),
        Argument("Commerce:Orders:HttpAddress", ordersHttp.ToString()),
        Argument("Commerce:Identity:ServerUrl", keycloak.ServerUrl.ToString()),
        Argument("Commerce:Identity:Realm", RealmName),
        Argument("Commerce:Identity:PublicIssuer", keycloak.Issuer.ToString()),
        Argument("Commerce:Identity:Transport", IsolatedDevelopment),
        Argument("Commerce:Identity:TokenEndpoint", keycloak.TokenEndpoint.ToString()),
        Argument("Commerce:Identity:ClientId", keycloak.AdminEdgeClientId),
        Argument("Commerce:Identity:ClientSecret", keycloak.AdminEdgeClientSecret),
    ];

    internal static string Argument(string key, string value) => "--" + key + "=" + value;

    /// <summary>
    /// Historical family provenance configured only for disposable fixture stores.
    /// Production leaves the map absent.
    /// </summary>
    /// <returns>The fixture-only configuration arguments.</returns>
    internal static IReadOnlyList<string> ProductFamilyHistoryArguments() =>
    [
        Argument("CommerceOrders:ProductFamilyHistory:Version", FixtureFamilyMapVersion),
        Argument("CommerceOrders:ProductFamilyHistory:Entries:0:OfferId", SharedOfferId),
        Argument("CommerceOrders:ProductFamilyHistory:Entries:0:Tier", "shared"),
        Argument("CommerceOrders:ProductFamilyHistory:Entries:0:ProductFamilyId", FixtureProductFamilyId),
        Argument("CommerceOrders:ProductFamilyHistory:Entries:0:EffectiveFrom", FixtureFamilyEffectiveFrom),
        Argument("CommerceOrders:ProductFamilyHistory:Entries:0:EffectiveTo", FixtureFamilyEffectiveTo),
        Argument("CommerceOrders:ProductFamilyHistory:Entries:0:Source", FixtureFamilySource),
        Argument("CommerceOrders:ProductFamilyHistory:Entries:1:OfferId", DedicatedOfferId),
        Argument("CommerceOrders:ProductFamilyHistory:Entries:1:Tier", "dedicated"),
        Argument("CommerceOrders:ProductFamilyHistory:Entries:1:ProductFamilyId", FixtureProductFamilyId),
        Argument("CommerceOrders:ProductFamilyHistory:Entries:1:EffectiveFrom", FixtureFamilyEffectiveFrom),
        Argument("CommerceOrders:ProductFamilyHistory:Entries:1:EffectiveTo", FixtureFamilyEffectiveTo),
        Argument("CommerceOrders:ProductFamilyHistory:Entries:1:Source", FixtureFamilySource),
    ];

    /// <summary>Adds one extra historical family entry to a fixture-only map.</summary>
    /// <param name="index">The zero-based entry index.</param>
    /// <param name="offerId">The exact historical offer id.</param>
    /// <param name="tier">The exact historical tier name.</param>
    /// <param name="productFamilyId">The historical family id.</param>
    /// <param name="effectiveFrom">The inclusive interval start.</param>
    /// <param name="effectiveTo">The exclusive interval end.</param>
    /// <param name="source">The provenance source record.</param>
    /// <returns>The configuration arguments for one entry.</returns>
    internal static IReadOnlyList<string> ProductFamilyHistoryEntry(
        int index,
        string offerId,
        string tier,
        string productFamilyId,
        DateTimeOffset effectiveFrom,
        DateTimeOffset effectiveTo,
        string source)
    {
        var prefix = "CommerceOrders:ProductFamilyHistory:Entries:" + index.ToString(System.Globalization.CultureInfo.InvariantCulture) + ":";
        return
        [
            Argument(prefix + "OfferId", offerId),
            Argument(prefix + "Tier", tier),
            Argument(prefix + "ProductFamilyId", productFamilyId),
            Argument(prefix + "EffectiveFrom", effectiveFrom.ToUniversalTime().ToString("O", System.Globalization.CultureInfo.InvariantCulture)),
            Argument(prefix + "EffectiveTo", effectiveTo.ToUniversalTime().ToString("O", System.Globalization.CultureInfo.InvariantCulture)),
            Argument(prefix + "Source", source),
        ];
    }

    private static void AddOrdersDependencies(
        List<string> args,
        string connection,
        CommerceRabbitMqFixture rabbit,
        CommerceRedisFixture redis,
        string? ordersReadConnection)
    {
        args.Add(Argument("ConnectionStrings:orders", connection));
        args.Add(Argument("ConnectionStrings:orders-read", ordersReadConnection ?? connection));
        args.Add(Argument("ConnectionStrings:rabbitmq", rabbit.Uri.ToString()));
        args.Add(Argument("ConnectionStrings:redis", redis.ConnectionString));
        args.Add(Argument("CommerceOrders:Redis:Standalone", "true"));
        args.Add(Argument("CommerceOrders:MessagingSchema", OrdersMessagingSchema));
        args.Add(Argument("CommerceOrders:Cursor:SigningKey", CursorSigningKey));
    }

    private static void AddOrdersListeners(List<string> args, Uri grpc, Uri http)
    {
        args.Add(Argument("Commerce:ServiceTransport", IsolatedDevelopment));
        args.Add(Argument("CommerceOrders:Listen:GrpcUrl", grpc.ToString()));
        args.Add(Argument("CommerceOrders:Listen:HttpUrl", http.ToString()));
    }

    private static void AddOrdersIdentity(List<string> args, CommerceKeycloakFixture keycloak)
    {
        args.Add(Argument("CommerceOrders:Identity:ServerUrl", keycloak.ServerUrl.ToString()));
        args.Add(Argument("CommerceOrders:Identity:Realm", RealmName));
        args.Add(Argument("CommerceOrders:Identity:PublicIssuer", keycloak.Issuer.ToString()));
        args.Add(Argument("CommerceOrders:Identity:Transport", IsolatedDevelopment));
        args.Add(Argument("CommerceOrders:Identity:Audience", "commerce-orders-http"));
        args.Add(Argument("CommerceOrders:Identity:TenantReaderClientId", TenantReaderClientId));
        args.Add(Argument("CommerceOrders:Identity:TenantReaderClientSecret", keycloak.TenantReaderSecret));
        args.Add(Argument("CommerceOrders:Identity:InternalClientIds:0", keycloak.LicensingWorkloadClientId));
    }

    private static void AddOrdersLicensing(List<string> args, CommerceKeycloakFixture keycloak, Uri licensingGrpc)
    {
        args.Add(Argument("CommerceOrders:Licensing:GrpcAddress", licensingGrpc.ToString()));
        args.Add(Argument("CommerceOrders:Workload:TokenEndpoint", keycloak.TokenEndpoint.ToString()));
        args.Add(Argument("CommerceOrders:Workload:ClientId", keycloak.OrdersWorkloadClientId));
        args.Add(Argument("CommerceOrders:Workload:ClientSecret", keycloak.OrdersWorkloadClientSecret));
        args.Add(Argument("CommerceOrders:Workload:Transport", IsolatedDevelopment));
    }

    private static void AddOrdersBilling(List<string> args, StripeProviderFixture stripe)
    {
        args.Add(Argument("CommerceOrders:Stripe:ApiBaseUrl", stripe.BaseUrl.ToString()));
        args.Add(Argument("CommerceOrders:Stripe:SecretKey", stripe.ApiKey));
        args.Add(Argument("CommerceOrders:Stripe:WebhookSecret", stripe.WebhookSecret));
        args.Add(Argument("CommerceOrders:Stripe:AccountId", StripeProviderFixture.AccountId));
        args.Add(Argument("CommerceOrders:Stripe:Mode", "test"));
        args.Add(Argument("CommerceOrders:Stripe:CheckoutOrigin", "https://checkout.stripe.test"));
        args.Add(Argument("CommerceOrders:Stripe:SuccessUrl", "https://storefront.test/orders/{orderId}?status=success"));
        args.Add(Argument("CommerceOrders:Stripe:CancelUrl", "https://storefront.test/orders/{orderId}?status=cancel"));
        args.Add(Argument("CommerceOrders:Stripe:WebhookToleranceSeconds", "300"));
        args.Add(Argument("CommerceOrders:Stripe:PriceIds:" + SharedOfferId, StripeProviderFixture.SharedPriceId));
        args.Add(Argument("CommerceOrders:Stripe:PriceIds:" + DedicatedOfferId, StripeProviderFixture.DedicatedPriceId));
        args.Add(Argument("CommerceOrders:Stripe:PriceIds:" + ReplicaAddOnCode, StripeProviderFixture.ReplicaPriceId));
    }

    private static void AddOrdersCatalog(List<string> args)
    {
        args.Add(Argument("CommerceOrders:Catalog:Currency", "USD"));
        args.Add(Argument("CommerceOrders:Catalog:Offers:0:OfferId", SharedOfferId));
        args.Add(Argument("CommerceOrders:Catalog:Offers:0:ProductFamilyId", "postgresql"));
        args.Add(Argument("CommerceOrders:Catalog:Offers:0:Tier", "shared"));
        args.Add(Argument("CommerceOrders:Catalog:Offers:0:DisplayName", "PostgreSQL shared monthly"));
        args.Add(Argument("CommerceOrders:Catalog:Offers:0:AmountMinor", "1000"));
        args.Add(Argument("CommerceOrders:Catalog:Offers:1:OfferId", DedicatedOfferId));
        args.Add(Argument("CommerceOrders:Catalog:Offers:1:ProductFamilyId", "postgresql"));
        args.Add(Argument("CommerceOrders:Catalog:Offers:1:Tier", "dedicated"));
        args.Add(Argument("CommerceOrders:Catalog:Offers:1:DisplayName", "PostgreSQL dedicated monthly"));
        args.Add(Argument("CommerceOrders:Catalog:Offers:1:AmountMinor", "3000"));
        args.Add(Argument("CommerceOrders:Catalog:Offers:1:AddOns:0:Code", ReplicaAddOnCode));
        args.Add(Argument("CommerceOrders:Catalog:Offers:1:AddOns:0:DisplayName", "Read replica access"));
        args.Add(Argument("CommerceOrders:Catalog:Offers:1:AddOns:0:AmountMinor", "500"));
        args.Add(Argument("CommerceOrders:Catalog:Offers:1:AddOns:1:Code", "unverifiedFixtureCapability"));
        args.Add(Argument("CommerceOrders:Catalog:Offers:1:AddOns:1:DisplayName", "Unsupported fixture add-on"));
        args.Add(Argument("CommerceOrders:Catalog:Offers:1:AddOns:1:AmountMinor", "200"));
    }

    private static void AddOrdersPlacements(List<string> args, CommerceKeycloakFixture keycloak, CommercePostgresFixture postgres)
    {
        args.Add(Argument("CommerceOrders:Placements:0:PlacementId", SharedPlacementId.ToString("D")));
        args.Add(Argument("CommerceOrders:Placements:0:Tier", "shared"));
        args.Add(Argument("CommerceOrders:Placements:0:PrimarySecretReference", SharedPlacementReference));
        args.Add(Argument("CommerceOrders:Placements:1:PlacementId", DedicatedPlacementId.ToString("D")));
        args.Add(Argument("CommerceOrders:Placements:1:Tier", "dedicated"));
        args.Add(Argument("CommerceOrders:Placements:1:PrimarySecretReference", DedicatedPlacementReference));
        args.Add(Argument("CommerceOrders:Placements:1:DedicatedTenantId", keycloak.TenantOneId.ToString("D")));
        args.Add(Argument("ConnectionStrings:" + SharedPlacementReference, postgres.SharedMarkerConnection));
        args.Add(Argument("ConnectionStrings:" + DedicatedPlacementReference, postgres.DedicatedMarkerConnection));
        if (postgres.HasDedicatedStandby)
        {
            args.Add(Argument("CommerceOrders:Placements:1:ReplicaSecretReference", DedicatedReplicaReference));
            args.Add(Argument("ConnectionStrings:" + DedicatedReplicaReference, postgres.DedicatedStandbyMarkerConnection));
        }
    }
}
