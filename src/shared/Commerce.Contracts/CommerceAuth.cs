using System.Security.Claims;
using System.Text.Json;
using Grpc.Core;
using Keycloak.AuthServices.Authorization;
using Keycloak.AuthServices.Common.Claims;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.IdentityModel.Tokens;
using SharedKernel.Core.MultiTenancy;
using SharedKernel.Infrastructure.Auth;

namespace Teck.Cloud.Commerce.Contracts;

/// <summary>Shared commerce audiences, permissions and host authentication composition.</summary>
/// <remarks>
/// Hosts bind <see cref="CommerceAuthOptions"/> from <see cref="CommerceAuthOptions.ConfigurationSection"/>.
/// Each host also registers its own <c lang="csharp">ITenantDirectory</c> (Keycloak-backed store) before serving.
/// </remarks>
public static class CommerceAuth
{
    /// <summary>The customer gateway's existing Keycloak audience.</summary>
    public const string CustomerGatewayAudience = "customer-gateway";

    /// <summary>The admin gateway's existing Keycloak audience.</summary>
    public const string AdminGatewayAudience = "admin-gateway";

    /// <summary>The Orders service's internal audience.</summary>
    public const string OrdersAudience = "commerce-orders";

    /// <summary>The Licensing service's internal audience.</summary>
    public const string LicensingAudience = "commerce-licensing";

    /// <summary>The customer edge's audience in the private workload topology.</summary>
    public const string CommerceCustomerGatewayAudience = "commerce-customer-gateway";

    /// <summary>The admin edge's audience in the private workload topology.</summary>
    public const string CommerceAdminGatewayAudience = "commerce-admin-gateway";

    /// <summary>The Orders HTTP audience presented by both edge gateways.</summary>
    public const string OrdersHttpAudience = "commerce-orders-http";

    /// <summary>The Orders gRPC audience presented only by the Licensing workload.</summary>
    public const string OrdersGrpcAudience = "commerce-orders-grpc";

    /// <summary>The Licensing gRPC audience presented only by the Orders workload.</summary>
    public const string LicensingGrpcAudience = "commerce-licensing-grpc";

    /// <summary>The Orders bearer scheme carrying the delegated <c lang="text">commerce-orders-http</c> audience.</summary>
    /// <remarks>
    /// The foundation composition registers this scheme as the default with the configured realm, issuer and
    /// HTTP audience, so HTTP policies name it explicitly instead of depending on a future default change.
    /// </remarks>
    public const string OrdersHttpAuthenticationScheme = JwtBearerDefaults.AuthenticationScheme;

    /// <summary>The named Orders bearer scheme for the private Licensing workload token.</summary>
    public const string OrdersGrpcAuthenticationScheme = "CommerceOrdersGrpc";

    /// <summary>The customer gateway workload client id.</summary>
    public const string CustomerGatewayClientId = "customer-gateway";

    /// <summary>The admin gateway workload client id.</summary>
    public const string AdminGatewayClientId = "admin-gateway";

    /// <summary>The Licensing workload client id.</summary>
    public const string LicensingClientId = "commerce-licensing";

    /// <summary>The customer edge's client id in the private workload topology.</summary>
    public const string CustomerEdgeClientId = "commerce-customer-gateway";

    /// <summary>The admin edge's client id in the private workload topology.</summary>
    public const string AdminEdgeClientId = "commerce-admin-gateway";

    /// <summary>The Orders service's client id for Licensing gRPC calls.</summary>
    public const string OrdersWorkloadClientId = "commerce-orders-workload";

    /// <summary>The Licensing service's client id for Orders gRPC calls.</summary>
    public const string LicensingWorkloadClientId = "commerce-licensing-workload";

    /// <summary>The customer permission and its same-named realm role.</summary>
    public const string CustomerPermission = "commerce.customer";

    /// <summary>The staff order-read permission and its same-named realm role.</summary>
    public const string OrdersReadPermission = "CommerceOrdersRead";

    /// <summary>The staff decision permission and its same-named realm role.</summary>
    public const string OrdersDecidePermission = "CommerceOrdersDecide";

    /// <summary>The staff placement-evidence permission and its same-named realm role.</summary>
    public const string PlacementRecordPermission = "CommercePlacementRecord";

    /// <summary>The customer gateway workload permission for internal license reads.</summary>
    public const string LicenseReadPermission = "CommerceLicenseRead";

    /// <summary>The Orders workload permission for internal license verification.</summary>
    public const string LicenseVerifyPermission = "CommerceLicenseVerify";

    /// <summary>The Licensing workload permission for the internal entitlement check.</summary>
    public const string EntitlementCheckPermission = "CommerceEntitlementCheck";

    /// <summary>The customer policy for catalog, basket and order operations.</summary>
    public const string CustomerPolicy = CustomerPermission;

    /// <summary>The admin order-list and detail policy.</summary>
    public const string OrdersReadPolicy = OrdersReadPermission;

    /// <summary>The admin approve/reject decision policy.</summary>
    public const string OrdersDecidePolicy = OrdersDecidePermission;

    /// <summary>The admin placement-evidence policy.</summary>
    public const string PlacementRecordPolicy = PlacementRecordPermission;

    /// <summary>The customer gateway workload policy for internal license reads.</summary>
    /// <remarks>
    /// Only the customer gateway's workload principal qualifies; the shared internal-client
    /// allowlist also names the admin gateway and Licensing itself, which must never read licenses.
    /// </remarks>
    public const string LicenseReadPolicy = LicenseReadPermission;

    /// <summary>The Orders workload policy for internal license verification.</summary>
    public const string LicenseVerifyPolicy = LicenseVerifyPermission;

    /// <summary>The internal entitlement-check workload policy.</summary>
    public const string EntitlementCheckPolicy = EntitlementCheckPermission;

    /// <summary>The gRPC metadata key carrying the already-authorized tenant.</summary>
    public const string TenantMetadataKey = "teck-tenant-id";

    /// <summary>The v2 metadata key binding a private call to its tenant.</summary>
    public const string TenantBindingMetadataKey = "teck-commerce-tenant-id";

    /// <summary>The v2 metadata key binding a private call to its order.</summary>
    public const string OrderBindingMetadataKey = "teck-commerce-order-id";

    /// <summary>The v2 metadata key binding a private call to its subscription.</summary>
    public const string SubscriptionBindingMetadataKey = "teck-commerce-subscription-id";

    /// <summary>The v2 metadata key binding a private call to its desired entitlement generation.</summary>
    public const string DesiredRevisionBindingMetadataKey = "teck-commerce-desired-revision";

    /// <summary>Reads <see cref="CommerceAuthOptions"/> from <see cref="CommerceAuthOptions.ConfigurationSection"/> settings.</summary>
    /// <param name="configuration">The host configuration.</param>
    /// <returns>Explicit, validated commerce identity settings.</returns>
    /// <exception cref="InvalidOperationException">A required or malformed setting is present.</exception>
    public static CommerceAuthOptions FromConfiguration(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var section = configuration.GetSection(CommerceAuthOptions.ConfigurationSection);
        var realm = section[nameof(CommerceAuthOptions.Realm)];
        return new CommerceAuthOptions
        {
            ServerUrl = OptionalUri(section, nameof(CommerceAuthOptions.ServerUrl))
                ?? throw new InvalidOperationException("Commerce:Identity:ServerUrl is required."),
            Realm = string.IsNullOrWhiteSpace(realm)
                ? throw new InvalidOperationException("Commerce:Identity:Realm is required.")
                : realm,
            PublicIssuer = OptionalUri(section, nameof(CommerceAuthOptions.PublicIssuer)),
            Transport = OptionalTransport(section),
            TokenEndpoint = OptionalUri(section, nameof(CommerceAuthOptions.TokenEndpoint)),
            ClientId = NullIfBlank(section[nameof(CommerceAuthOptions.ClientId)]),
            ClientSecret = NullIfBlank(section[nameof(CommerceAuthOptions.ClientSecret)]),
            InternalClientIds = ConfiguredClientIds(section),
        };
    }

    /// <summary>Adds customer gateway bearer authentication, the customer policy and outbound credentials.</summary>
    /// <param name="services">Host registrations.</param>
    /// <param name="options">Trusted identity and this gateway's OAuth client.</param>
    /// <returns>The service collection.</returns>
    public static IServiceCollection AddCommerceCustomerGatewayAuth(this IServiceCollection services, CommerceAuthOptions options)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);
        services.TryAddScoped<OperationContext>();
        _ = services.AddFoundationKeycloakAuthentication(Keycloak(options, CommerceCustomerGatewayAudience));
        _ = services.AddAuthorizationBuilder().AddPolicy(CustomerPolicy, policy => policy
            .RequireAuthenticatedUser()
            .RequireOrganizationMembership()
            .RequireRealmRoles(CustomerPermission));
        AddOutboundCredentials(services, options);
        _ = services.AddScoped<IAccessTokenProvider, CustomerGatewayTokenProvider>();
        return services;
    }

    /// <summary>Adds admin gateway bearer authentication, the three staff policies and outbound credentials.</summary>
    /// <param name="services">Host registrations.</param>
    /// <param name="options">Trusted identity and this gateway's OAuth client.</param>
    /// <returns>The service collection.</returns>
    public static IServiceCollection AddCommerceAdminGatewayAuth(this IServiceCollection services, CommerceAuthOptions options)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);
        services.TryAddScoped<OperationContext>();
        _ = services.AddFoundationKeycloakAuthentication(Keycloak(options, CommerceAdminGatewayAudience));
        AddStaffPolicies(services.AddAuthorizationBuilder());
        AddOutboundCredentials(services, options);
        _ = services.AddScoped<IAccessTokenProvider, AdminGatewayTokenProvider>();
        return services;
    }

    /// <summary>Adds the v2 Orders service authentication, private workload policies and gRPC scope resolution.</summary>
    /// <param name="services">Host registrations.</param>
    /// <param name="options">Trusted identity settings.</param>
    /// <returns>The service collection.</returns>
    /// <remarks>
    /// The default bearer scheme validates the delegated <c lang="text">commerce-orders-http</c> audience
    /// from the customer and admin edges; the named <see cref="OrdersGrpcAuthenticationScheme"/> validates
    /// <c lang="text">commerce-orders-grpc</c>. The only private RPC is
    /// <c lang="text">CheckCurrentEntitlement</c>, callable by the
    /// <c lang="text">commerce-licensing-workload</c> client with <c lang="text">CommerceEntitlementCheck</c>.
    /// </remarks>
    public static IServiceCollection AddCommerceOrdersServiceAuthV2(this IServiceCollection services, CommerceAuthOptions options)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);
        services.TryAddScoped<OperationContext>();
        _ = services.AddFoundationKeycloakAuthentication(Keycloak(options, OrdersHttpAudience));
        AddOrdersGrpcJwtScheme(services, options);
        _ = RequireInternalClients(options);
        var authorization = services.AddAuthorizationBuilder();
        _ = authorization.AddPolicy(CustomerPolicy, policy => policy
            .AddAuthenticationSchemes(OrdersHttpAuthenticationScheme)
            .RequireAuthenticatedUser()
            .RequireOrganizationMembership()
            .RequireRealmRoles(CustomerPermission)
            .RequireKeycloakAuthorizedParty(CustomerEdgeClientId));
        AddOrdersStaffPolicies(authorization);
        _ = authorization.AddPolicy(EntitlementCheckPolicy, policy => policy
            .AddAuthenticationSchemes(OrdersGrpcAuthenticationScheme)
            .RequireAuthenticatedUser()
            .RequireRealmRoles(EntitlementCheckPermission)
            .RequireKeycloakAuthorizedParty(LicensingWorkloadClientId));
        _ = services.AddSingleton(options);
        _ = services.AddSingleton<CommerceScopeInterceptor>();
        _ = services.AddGrpc(grpc => grpc.Interceptors.Add<CommerceScopeInterceptor>());
        return services;
    }

    /// <summary>Adds Orders service authentication using the v2 private workload composition.</summary>
    /// <param name="services">Host registrations.</param>
    /// <param name="options">Trusted identity settings.</param>
    /// <returns>The service collection.</returns>
    public static IServiceCollection AddCommerceOrdersServiceAuth(this IServiceCollection services, CommerceAuthOptions options) =>
        services.AddCommerceOrdersServiceAuthV2(options);

    /// <summary>Adds the v2 Licensing service authentication, the two Orders-workload policies, gRPC scope resolution and Orders credentials.</summary>
    /// <param name="services">Host registrations.</param>
    /// <param name="options">Trusted identity and this service's OAuth client.</param>
    /// <returns>The service collection.</returns>
    /// <remarks>
    /// Both private RPCs are callable only by <c lang="text">commerce-orders-workload</c> over the
    /// <c lang="text">commerce-licensing-grpc</c> audience. <c lang="text">GetCurrentLicense</c> requires
    /// <c lang="text">CommerceLicenseRead</c>; <c lang="text">VerifyLicense</c> requires
    /// <c lang="text">CommerceLicenseVerify</c>.
    /// </remarks>
    public static IServiceCollection AddCommerceLicensingServiceAuthV2(this IServiceCollection services, CommerceAuthOptions options)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);
        services.TryAddScoped<OperationContext>();
        _ = services.AddFoundationKeycloakAuthentication(Keycloak(options, LicensingGrpcAudience));
        _ = RequireInternalClients(options);
        var authorization = services.AddAuthorizationBuilder();
        _ = authorization.AddPolicy(LicenseReadPolicy, policy => policy
            .RequireAuthenticatedUser()
            .RequireRealmRoles(LicenseReadPermission)
            .RequireKeycloakAuthorizedParty(OrdersWorkloadClientId));
        _ = authorization.AddPolicy(LicenseVerifyPolicy, policy => policy
            .RequireAuthenticatedUser()
            .RequireRealmRoles(LicenseVerifyPermission)
            .RequireKeycloakAuthorizedParty(OrdersWorkloadClientId));
        _ = services.AddSingleton(options);
        _ = services.AddSingleton<CommerceScopeInterceptor>();
        _ = services.AddGrpc(grpc => grpc.Interceptors.Add<CommerceScopeInterceptor>());
        AddOutboundCredentials(services, options);
        _ = services.AddScoped<IAccessTokenProvider, LicensingTokenProvider>();
        return services;
    }

    /// <summary>Adds Licensing service authentication using the v2 private workload composition.</summary>
    /// <param name="services">Host registrations.</param>
    /// <param name="options">Trusted identity and this service's OAuth client.</param>
    /// <returns>The service collection.</returns>
    public static IServiceCollection AddCommerceLicensingServiceAuth(this IServiceCollection services, CommerceAuthOptions options) =>
        services.AddCommerceLicensingServiceAuthV2(options);

    /// <summary>Adds the Orders service's Licensing workload client credentials for the internal entitlement calls.</summary>
    /// <param name="services">Host registrations.</param>
    /// <param name="options">Trusted identity and this service's OAuth client.</param>
    /// <returns>The service collection.</returns>
    /// <exception cref="InvalidOperationException">The token endpoint, client id or client secret is absent.</exception>
    public static IServiceCollection AddCommerceOrdersWorkloadCredentials(this IServiceCollection services, CommerceAuthOptions options)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);
        RegisterOAuthTokenClient(services, options);
        _ = services.AddScoped<IAccessTokenProvider, OrdersWorkloadTokenProvider>();
        return services;
    }

    /// <summary>Adds audience-scoped bearer credentials and the validated tenant metadata to a gRPC client.</summary>
    /// <param name="builder">The gRPC client builder.</param>
    /// <param name="audience">The required downstream audience.</param>
    /// <param name="transport">HTTPS unless explicitly protected by ambient mTLS or an isolated development boundary.</param>
    /// <returns>The configured client builder.</returns>
    public static IHttpClientBuilder AddCommerceOperationCredentials(this IHttpClientBuilder builder, string audience, IdentityTransport transport = IdentityTransport.Https)
    {
        ArgumentNullException.ThrowIfNull(builder);
        _ = builder.AddOperationCredentials(audience, transport);
        return builder.AddCallCredentials((_, metadata, provider) =>
        {
            var tenant = provider.GetRequiredService<OperationContext>().Scope.TenantId
                ?? throw new InvalidOperationException("Commerce calls require an established tenant scope.");
            metadata.Add(TenantMetadataKey, tenant);
            return Task.CompletedTask;
        });
    }

    /// <summary>Reads the validated bearer token from the current request.</summary>
    /// <param name="context">The authenticated request.</param>
    /// <returns>The raw access token; never log it.</returns>
    /// <exception cref="UnauthorizedAccessException">The request has no bearer credentials.</exception>
    public static string OriginToken(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        const string Scheme = "Bearer ";
        var header = context.Request.Headers.Authorization.ToString();
        var token = header.StartsWith(Scheme, StringComparison.OrdinalIgnoreCase) ? header[Scheme.Length..].Trim() : string.Empty;
        return token.Length == 0
            ? throw new UnauthorizedAccessException("A validated bearer token is required.")
            : token;
    }

    /// <summary>Reads the single validated organization alias from the current principal.</summary>
    /// <param name="context">The authenticated request.</param>
    /// <returns>The selected organization alias.</returns>
    /// <exception cref="InvalidOperationException">The membership is absent, malformed or ambiguous.</exception>
    public static string SelectedOrganizationAlias(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        try
        {
            var organizations = context.User.GetOrganizations();
            return organizations.Count == 1 && !string.IsNullOrWhiteSpace(organizations[0].Alias)
                ? organizations[0].Alias
                : throw new InvalidOperationException("Exactly one validated organization alias is required.");
        }
        catch (JsonException exception)
        {
            throw new InvalidOperationException("The organization membership claim is malformed.", exception);
        }
    }

    /// <summary>Reads the single validated organization identifier from the current principal.</summary>
    /// <param name="context">The authenticated request.</param>
    /// <returns>The canonical organization UUID.</returns>
    /// <exception cref="InvalidOperationException">The membership is absent, malformed or ambiguous.</exception>
    public static string SelectedOrganizationId(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        try
        {
            var organizations = context.User.GetOrganizations();
            return organizations.Count == 1 && Guid.TryParseExact(organizations[0].Id, "D", out var parsed)
                ? parsed.ToString("D")
                : throw new InvalidOperationException("Exactly one validated organization UUID is required.");
        }
        catch (JsonException exception)
        {
            throw new InvalidOperationException("The organization membership claim is malformed.", exception);
        }
    }

    /// <summary>Reads the single authorized-party client id from the validated principal.</summary>
    /// <param name="principal">The validated token principal.</param>
    /// <returns>The exact client id, or null when the claim is missing or ambiguous.</returns>
    public static string? CallerClientId(ClaimsPrincipal principal)
    {
        ArgumentNullException.ThrowIfNull(principal);
        var authorizedParty = SingleClaim(principal, "azp");
        return authorizedParty ?? SingleClaim(principal, "client_id");
    }

    /// <summary>Reads exactly one required v2 binding metadata value from a private call.</summary>
    /// <param name="context">The gRPC call.</param>
    /// <param name="key">One of the <see cref="TenantBindingMetadataKey"/> constants.</param>
    /// <returns>The single raw metadata value; callers validate its canonical binding.</returns>
    /// <exception cref="RpcException">The entry is absent, repeated or blank.</exception>
    public static string RequireBindingMetadata(ServerCallContext context, string key)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        var values = context.RequestHeaders
            .Where(entry => string.Equals(entry.Key, key, StringComparison.Ordinal))
            .Take(2)
            .ToArray();
        return values.Length == 1 && !string.IsNullOrWhiteSpace(values[0].Value)
            ? values[0].Value
            : throw CommerceRpc.Error(CommerceErrorCodes.InvalidRequest);
    }

    /// <summary>Reads an optional single v2 binding metadata value from a private call.</summary>
    /// <param name="context">The gRPC call.</param>
    /// <param name="key">One of the <see cref="TenantBindingMetadataKey"/> constants.</param>
    /// <returns>The single raw metadata value, or null when the caller omitted it.</returns>
    /// <exception cref="RpcException">The entry is repeated or blank.</exception>
    public static string? OptionalBindingMetadata(ServerCallContext context, string key)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        var values = context.RequestHeaders
            .Where(entry => string.Equals(entry.Key, key, StringComparison.Ordinal))
            .Take(2)
            .ToArray();
        return values.Length switch
        {
            0 => null,
            1 when !string.IsNullOrWhiteSpace(values[0].Value) => values[0].Value,
            _ => throw CommerceRpc.Error(CommerceErrorCodes.InvalidRequest),
        };
    }

    /// <summary>Requires at least one unique, nonblank internal client id.</summary>
    /// <param name="options">The host identity settings.</param>
    /// <returns>The validated internal client ids.</returns>
    /// <exception cref="InvalidOperationException">The allowlist is empty, blank or duplicated.</exception>
    internal static string[] RequireInternalClients(CommerceAuthOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var clients = options.InternalClientIds.ToArray();
        return clients.Length > 0
            && clients.All(client => !string.IsNullOrWhiteSpace(client))
            && clients.Distinct(StringComparer.Ordinal).Take(clients.Length + 1).Count() == clients.Length
            ? clients
            : throw new InvalidOperationException(
                "Commerce:Identity:InternalClientIds requires at least one unique nonblank internal client id.");
    }

    internal static HttpContext RequireValidatedContext(IHttpContextAccessor accessor)
    {
        ArgumentNullException.ThrowIfNull(accessor);
        var http = accessor.HttpContext ?? throw new InvalidOperationException("A validated commerce request is required.");
        return http.User.Identity?.IsAuthenticated == true
            ? http
            : throw new UnauthorizedAccessException("The request has no validated principal.");
    }

    private static KeycloakServiceOptions Keycloak(CommerceAuthOptions options, string audience) => new()
    {
        ServerUrl = options.ServerUrl,
        Realm = options.Realm,
        Audience = audience,
        PublicIssuer = options.PublicIssuer,
        Transport = options.Transport,
    };

    private static void AddStaffPolicies(AuthorizationBuilder authorization)
    {
        _ = authorization.AddPolicy(OrdersReadPolicy, policy => policy.RequireAuthenticatedUser().RequireRealmRoles(OrdersReadPermission));
        _ = authorization.AddPolicy(OrdersDecidePolicy, policy => policy.RequireAuthenticatedUser().RequireRealmRoles(OrdersDecidePermission));
        _ = authorization.AddPolicy(PlacementRecordPolicy, policy => policy.RequireAuthenticatedUser().RequireRealmRoles(PlacementRecordPermission));
    }

    private static void AddOrdersStaffPolicies(AuthorizationBuilder authorization)
    {
        _ = authorization.AddPolicy(OrdersReadPolicy, policy => policy
            .AddAuthenticationSchemes(OrdersHttpAuthenticationScheme)
            .RequireAuthenticatedUser()
            .RequireRealmRoles(OrdersReadPermission)
            .RequireKeycloakAuthorizedParty(AdminEdgeClientId));
        _ = authorization.AddPolicy(OrdersDecidePolicy, policy => policy
            .AddAuthenticationSchemes(OrdersHttpAuthenticationScheme)
            .RequireAuthenticatedUser()
            .RequireRealmRoles(OrdersDecidePermission)
            .RequireKeycloakAuthorizedParty(AdminEdgeClientId));
        _ = authorization.AddPolicy(PlacementRecordPolicy, policy => policy
            .AddAuthenticationSchemes(OrdersHttpAuthenticationScheme)
            .RequireAuthenticatedUser()
            .RequireRealmRoles(PlacementRecordPermission)
            .RequireKeycloakAuthorizedParty(AdminEdgeClientId));
    }

    private static void AddOrdersGrpcJwtScheme(IServiceCollection services, CommerceAuthOptions options)
    {
        var issuer = Issuer(options);
        var realmUrl = options.ServerUrl.AbsoluteUri.TrimEnd('/')
            + "/realms/" + Uri.EscapeDataString(options.Realm);
        _ = services.AddAuthentication().AddJwtBearer(OrdersGrpcAuthenticationScheme, jwt =>
        {
            jwt.Authority = issuer;
            jwt.MetadataAddress = realmUrl + "/.well-known/openid-configuration";
            jwt.RequireHttpsMetadata = options.Transport == IdentityTransport.Https;
            jwt.MapInboundClaims = false;
            jwt.SaveToken = true;
            jwt.IncludeErrorDetails = false;
            jwt.BackchannelTimeout = TimeSpan.FromSeconds(10);
            jwt.BackchannelHttpHandler = new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false };
            jwt.TokenValidationParameters.ValidIssuer = issuer;
            jwt.TokenValidationParameters.ValidAudience = OrdersGrpcAudience;
            jwt.TokenValidationParameters.IssuerValidator = (candidate, _, _) =>
                string.Equals(candidate, issuer, StringComparison.Ordinal)
                    ? candidate
                    : throw new SecurityTokenInvalidIssuerException("The token issuer does not match the configured public issuer.");
            jwt.TokenValidationParameters.ValidateIssuer = true;
            jwt.TokenValidationParameters.ValidateAudience = true;
            jwt.TokenValidationParameters.ValidateLifetime = true;
            jwt.TokenValidationParameters.RequireSignedTokens = true;
            jwt.TokenValidationParameters.RequireExpirationTime = true;
            jwt.TokenValidationParameters.ClockSkew = TimeSpan.FromSeconds(30);
        });
    }

    private static string Issuer(CommerceAuthOptions options) =>
        (options.PublicIssuer ?? new Uri(
            options.ServerUrl.AbsoluteUri.TrimEnd('/') + "/realms/" + Uri.EscapeDataString(options.Realm)))
        .AbsoluteUri.TrimEnd('/');

    private static void AddOutboundCredentials(IServiceCollection services, CommerceAuthOptions options)
    {
        _ = services.AddHttpContextAccessor();
        RegisterOAuthTokenClient(services, options);
    }

    private static void RegisterOAuthTokenClient(IServiceCollection services, CommerceAuthOptions options)
    {
        var endpoint = options.TokenEndpoint;
        var clientId = options.ClientId;
        var clientSecret = options.ClientSecret;
        if (endpoint is null || string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(clientSecret))
        {
            throw new InvalidOperationException("Commerce:Identity:TokenEndpoint, ClientId and ClientSecret are required for outbound commerce credentials.");
        }

        _ = services.AddOAuthTokenClient(new OAuthClientOptions
        {
            TokenEndpoint = endpoint,
            ClientId = clientId,
            ClientSecret = clientSecret,
            Transport = options.Transport,
        });
    }

    private static Uri? OptionalUri(IConfigurationSection section, string name)
    {
        var value = section[name];
        return value switch
        {
            _ when string.IsNullOrWhiteSpace(value) => null,
            _ when Uri.TryCreate(value, UriKind.Absolute, out var uri) => uri,
            _ => throw new InvalidOperationException("Commerce:Identity:" + name + " must be an absolute URI."),
        };
    }

    private static IdentityTransport OptionalTransport(IConfigurationSection section)
    {
        var value = section[nameof(CommerceAuthOptions.Transport)];
        return value switch
        {
            _ when string.IsNullOrWhiteSpace(value) => IdentityTransport.Https,
            _ when Enum.TryParse<IdentityTransport>(value, ignoreCase: true, out var transport) && Enum.IsDefined(transport) => transport,
            _ => throw new InvalidOperationException("Commerce:Identity:Transport is invalid."),
        };
    }

    private static IReadOnlyList<string> ConfiguredClientIds(IConfigurationSection section)
    {
        var values = section.GetSection(nameof(CommerceAuthOptions.InternalClientIds))
            .GetChildren()
            .Select(child => child.Value)
            .ToArray();
        var clients = values.Length == 0
            ? (IEnumerable<string?>)CommerceAuthOptions.DefaultInternalClientIds
            : values;
        return clients.All(value => !string.IsNullOrWhiteSpace(value))
            ? [.. clients.Select(value => value!)]
            : throw new InvalidOperationException("Commerce:Identity:InternalClientIds entries must be nonblank.");
    }

    private static string? SingleClaim(ClaimsPrincipal principal, string type)
    {
        var claims = principal.FindAll(type).Take(2).ToArray();
        return claims.Length == 1 && !string.IsNullOrWhiteSpace(claims[0].Value) ? claims[0].Value : null;
    }

    private static string? NullIfBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
}
