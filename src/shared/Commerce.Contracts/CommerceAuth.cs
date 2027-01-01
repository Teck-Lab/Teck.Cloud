using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using Grpc.Core;
using Keycloak.AuthServices.Common.Claims;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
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

    /// <summary>The named Orders scheme bound to the customer realm and delegated HTTP audience.</summary>
    public const string CommerceCustomerHttpAuthenticationScheme = "CommerceCustomerHttp";

    /// <summary>The named Orders scheme bound to the admin realm and delegated HTTP audience.</summary>
    public const string CommerceAdminHttpAuthenticationScheme = "CommerceAdminHttp";

    /// <summary>The named Licensing scheme bound to the admin realm and private Licensing audience.</summary>
    public const string CommerceLicensingGrpcAuthenticationScheme = "CommerceLicensingGrpc";

    /// <summary>The customer web client authorized party at edge ingress.</summary>
    public const string CustomerWebClientId = "storefront";

    /// <summary>The admin web client authorized party at edge ingress.</summary>
    public const string AdminWebClientId = "admin";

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
        if (string.IsNullOrWhiteSpace(realm))
        {
            throw new InvalidOperationException("Commerce:Identity:Realm is required.");
        }

        var serverUrl = OptionalUri(section, nameof(CommerceAuthOptions.ServerUrl))
            ?? throw new InvalidOperationException("Commerce:Identity:ServerUrl is required.");
        var publicIssuer = OptionalUri(section, nameof(CommerceAuthOptions.PublicIssuer));
        var customerServerUrl = OptionalUri(section, nameof(CommerceAuthOptions.CustomerServerUrl)) ?? serverUrl;
        var adminServerUrl = OptionalUri(section, nameof(CommerceAuthOptions.AdminServerUrl)) ?? serverUrl;
        var customerRealm = NullIfBlank(section[nameof(CommerceAuthOptions.CustomerRealm)]) ?? realm;
        var adminRealm = NullIfBlank(section[nameof(CommerceAuthOptions.AdminRealm)]) ?? realm;
        return new CommerceAuthOptions
        {
            ServerUrl = serverUrl,
            LocalPasswordSignIn = section.GetValue<bool>(nameof(CommerceAuthOptions.LocalPasswordSignIn)),
            IsolatedPreview = section.GetValue<bool>(nameof(CommerceAuthOptions.IsolatedPreview)),
            EnableScalarClient = configuration.GetValue<bool>("Commerce:ApiCatalog:Enabled") && configuration["Commerce:ApiCatalog:ListenUrl"] is null,
            Realm = realm,
            PublicIssuer = publicIssuer,
            Transport = OptionalTransport(section),
            CustomerServerUrl = customerServerUrl,
            CustomerRealm = customerRealm,
            CustomerIssuer = OptionalUri(section, nameof(CommerceAuthOptions.CustomerIssuer))
                ?? (ReferenceEquals(customerServerUrl, serverUrl) && string.Equals(customerRealm, realm, StringComparison.Ordinal)
                    ? publicIssuer
                    : null)
                ?? CommerceIdentityBoundary.DeriveIssuer(customerServerUrl, customerRealm),
            AdminServerUrl = adminServerUrl,
            AdminRealm = adminRealm,
            AdminIssuer = OptionalUri(section, nameof(CommerceAuthOptions.AdminIssuer))
                ?? (ReferenceEquals(adminServerUrl, serverUrl) && string.Equals(adminRealm, realm, StringComparison.Ordinal)
                    ? publicIssuer
                    : null)
                ?? CommerceIdentityBoundary.DeriveIssuer(adminServerUrl, adminRealm),
            TokenEndpoint = OptionalUri(section, nameof(CommerceAuthOptions.TokenEndpoint)),
            ClientId = NullIfBlank(section[nameof(CommerceAuthOptions.ClientId)]),
            ClientSecret = NullIfBlank(section[nameof(CommerceAuthOptions.ClientSecret)]),
            InternalClientIds = ConfiguredClientIds(section),
        };
    }

    /// <summary>Adds customer gateway bearer authentication, the customer policy and outbound credentials.</summary>
    /// <param name="services">Host registrations.</param>
    /// <param name="options">Trusted identity and this gateway's OAuth client.</param>
    /// <param name="environmentName">Host environment; Testing keeps the fixture's Orders audience profile.</param>
    /// <returns>The service collection.</returns>
    public static IServiceCollection AddCommerceCustomerGatewayAuth(
        this IServiceCollection services,
        CommerceAuthOptions options,
        string? environmentName = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);
        services.TryAddScoped<OperationContext>();
        _ = services.AddSingleton(options);
        _ = services.AddFoundationKeycloakAuthentication(Keycloak(options, CommerceCustomerGatewayAudience, options.CustomerBoundary));
        EnforceEdgeIngressValidation(services, CommerceCustomerGatewayAudience, CustomerWebClientId, options.EnableScalarClient, environmentName);
        AddIssuerBoundJwtScheme(services, CommerceCustomerHttpAuthenticationScheme, options.CustomerBoundary, OrdersHttpAudience, options.Transport);
        AddDelegatedTokenValidation(services, CommerceCustomerHttpAuthenticationScheme);
        _ = services.AddAuthorizationBuilder().AddPolicy(CustomerPolicy, policy => policy
            .RequireAuthenticatedUser()
            .RequireAssertion(context => HasSingleOrganization(context.User))
            .RequireClientRoles(CommerceCustomerGatewayAudience, CustomerPermission));
        AddOutboundCredentials(services, options);
        _ = services.AddScoped<IAccessTokenProvider, CustomerGatewayTokenProvider>();
        return services;
    }

    /// <summary>Adds admin gateway bearer authentication, the three staff policies and outbound credentials.</summary>
    /// <param name="services">Host registrations.</param>
    /// <param name="options">Trusted identity and this gateway's OAuth client.</param>
    /// <param name="environmentName">Host environment; Testing keeps the fixture's Orders audience profile.</param>
    /// <returns>The service collection.</returns>
    /// <exception cref="InvalidOperationException">Password-only login was requested outside local development.</exception>
    public static IServiceCollection AddCommerceAdminGatewayAuth(
        this IServiceCollection services,
        CommerceAuthOptions options,
        string? environmentName = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);
        var loopback = options.AdminBoundary.Issuer.IsLoopback && options.AdminBoundary.ServerUrl.IsLoopback && options.ServerUrl.IsLoopback;
        if (options.LocalPasswordSignIn && (!string.Equals(environmentName, "Development", StringComparison.OrdinalIgnoreCase)
            || options.Transport != IdentityTransport.IsolatedDevelopment
            || !(loopback || options.IsolatedPreview)))
        {
            throw new InvalidOperationException("Password-only staff login requires the isolated Development loopback realm or an explicitly isolated preview.");
        }

        services.TryAddScoped<OperationContext>();
        _ = services.AddSingleton(options);
        _ = services.AddFoundationKeycloakAuthentication(Keycloak(options, CommerceAdminGatewayAudience, options.AdminBoundary));
        EnforceEdgeIngressValidation(services, CommerceAdminGatewayAudience, AdminWebClientId, options.EnableScalarClient, environmentName);
        AddIssuerBoundJwtScheme(services, CommerceAdminHttpAuthenticationScheme, options.AdminBoundary, OrdersHttpAudience, options.Transport);
        AddDelegatedTokenValidation(services, CommerceAdminHttpAuthenticationScheme);
        _ = services.AddKeycloakAssurance();

        // The Admin BFF boundary requires native ACR 2 and the original authentication age on every
        // administrative route policy. The disposable Keycloak fixture mints real direct-grant staff
        // tokens, which are browser-less grants: they carry ACR 1 and no auth_time. The Testing profile
        // and an explicitly isolated password-only preview/local realm keep those principals usable;
        // every other environment fails closed on assurance.
        AddStaffPolicies(
            services.AddAuthorizationBuilder(),
            CommerceAdminGatewayAudience,
            requireAssurance: !IsTestingFixture(environmentName) && !options.LocalPasswordSignIn);
        AddOutboundCredentials(services, options);
        _ = services.AddScoped<IAccessTokenProvider, AdminGatewayTokenProvider>();
        return services;
    }

    /// <summary>Adds Orders service authentication, private workload policies and gRPC scope resolution.</summary>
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
    public static IServiceCollection AddCommerceOrdersServiceAuth(this IServiceCollection services, CommerceAuthOptions options)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);
        services.TryAddScoped<OperationContext>();
        AddOrdersAuthorizationServer(services, options);
        AddIssuerBoundJwtScheme(services, CommerceCustomerHttpAuthenticationScheme, options.CustomerBoundary, OrdersHttpAudience, options.Transport);
        AddIssuerBoundJwtScheme(services, CommerceAdminHttpAuthenticationScheme, options.AdminBoundary, OrdersHttpAudience, options.Transport);
        AddIssuerBoundJwtScheme(services, OrdersGrpcAuthenticationScheme, options.AdminBoundary, OrdersGrpcAudience, options.Transport);
        _ = RequireInternalClients(options);
        var authorization = services.AddAuthorizationBuilder();
        _ = authorization.AddPolicy(CustomerPolicy, policy => policy
            .AddAuthenticationSchemes(CommerceCustomerHttpAuthenticationScheme)
            .RequireAuthenticatedUser()
            .RequireAssertion(context => HasSingleOrganization(context.User))
            .RequireClientRoles(OrdersHttpAudience, CustomerPermission)
            .RequireKeycloakAuthorizedParty(CustomerEdgeClientId));
        AddOrdersStaffPolicies(authorization);
        _ = authorization.AddPolicy(EntitlementCheckPolicy, policy => policy
            .AddAuthenticationSchemes(OrdersGrpcAuthenticationScheme)
            .RequireAuthenticatedUser()
            .RequireClientRoles(OrdersGrpcAudience, EntitlementCheckPermission)
            .RequireKeycloakAuthorizedParty(LicensingWorkloadClientId));
        _ = services.AddSingleton(options);
        _ = services.AddSingleton<CommerceScopeInterceptor>();
        _ = services.AddGrpc(grpc => grpc.Interceptors.Add<CommerceScopeInterceptor>());
        return services;
    }

    /// <summary>Adds Licensing service authentication, the two Orders-workload policies, gRPC scope resolution and Orders credentials.</summary>
    /// <param name="services">Host registrations.</param>
    /// <param name="options">Trusted identity and this service's OAuth client.</param>
    /// <returns>The service collection.</returns>
    /// <remarks>
    /// Both private RPCs are callable only by <c lang="text">commerce-orders-workload</c> over the
    /// <c lang="text">commerce-licensing-grpc</c> audience. <c lang="text">GetCurrentLicense</c> requires
    /// <c lang="text">CommerceLicenseRead</c>; <c lang="text">VerifyLicense</c> requires
    /// <c lang="text">CommerceLicenseVerify</c>.
    /// </remarks>
    public static IServiceCollection AddCommerceLicensingServiceAuth(this IServiceCollection services, CommerceAuthOptions options)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);
        services.TryAddScoped<OperationContext>();
        AddIssuerBoundJwtScheme(services, CommerceLicensingGrpcAuthenticationScheme, options.AdminBoundary, LicensingGrpcAudience, options.Transport);
        _ = RequireInternalClients(options);
        var authorization = services.AddAuthorizationBuilder();
        _ = authorization.AddPolicy(LicenseReadPolicy, policy => policy
            .AddAuthenticationSchemes(CommerceLicensingGrpcAuthenticationScheme)
            .RequireAuthenticatedUser()
            .RequireClientRoles(LicensingGrpcAudience, LicenseReadPermission)
            .RequireKeycloakAuthorizedParty(OrdersWorkloadClientId));
        _ = authorization.AddPolicy(LicenseVerifyPolicy, policy => policy
            .AddAuthenticationSchemes(CommerceLicensingGrpcAuthenticationScheme)
            .RequireAuthenticatedUser()
            .RequireClientRoles(LicensingGrpcAudience, LicenseVerifyPermission)
            .RequireKeycloakAuthorizedParty(OrdersWorkloadClientId));
        _ = services.AddSingleton(options);
        _ = services.AddSingleton<CommerceScopeInterceptor>();
        _ = services.AddGrpc(grpc => grpc.Interceptors.Add<CommerceScopeInterceptor>());
        AddOutboundCredentials(services, options);
        _ = services.AddScoped<IAccessTokenProvider, LicensingTokenProvider>();
        return services;
    }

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

    /// <summary>Requires each named client role under exactly one resource-access claim for the audience client.</summary>
    /// <param name="policy">A policy composed with native JWT validation and an exact audience check.</param>
    /// <param name="resource">The client resource whose roles authorize this boundary, never a realm role.</param>
    /// <param name="roles">The exact client roles the authenticated principal must carry.</param>
    /// <returns>The existing policy builder.</returns>
    /// <exception cref="ArgumentException">The resource or role list is empty or contains a blank value.</exception>
    public static AuthorizationPolicyBuilder RequireClientRoles(
        this AuthorizationPolicyBuilder policy,
        string resource,
        params string[] roles)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentException.ThrowIfNullOrWhiteSpace(resource);
        ArgumentNullException.ThrowIfNull(roles);
        return roles.Length > 0 && roles.All(static role => !string.IsNullOrWhiteSpace(role))
            ? policy.RequireAssertion(context => HasClientRoles(context, resource, roles))
            : throw new ArgumentException("At least one nonblank client role is required.", nameof(roles));
    }

    /// <summary>Cryptographically validates an exchanged token, then verifies it preserved the ingress identity.</summary>
    /// <param name="accessToken">The token returned by the configured realm's token exchange.</param>
    /// <param name="ingress">The already validated ingress principal.</param>
    /// <param name="services">The host services exposing the configured issuer-bound validation scheme.</param>
    /// <param name="expectedIssuer">The exact issuer of the realm that performed the exchange.</param>
    /// <param name="expectedAudience">The single protected delegated audience.</param>
    /// <param name="expectedAuthorizedParty">The exact edge client that performed the exchange.</param>
    /// <param name="requireOrganizationMembership">Whether the customer organization UUID must be identical.</param>
    /// <param name="requiredResourceRole">An optional exact client role required on the delegated audience.</param>
    /// <param name="cancellationToken">Operation cancellation.</param>
    /// <returns>A task that completes when the cryptographic and continuity checks pass.</returns>
    /// <exception cref="InvalidOperationException">The token signature or a continuity, lifetime, audience or party component was invalid.</exception>
    /// <exception cref="HttpRequestException">The configured issuer metadata is unavailable.</exception>
    public static ValueTask ValidateDelegatedIdentityAsync(
        string accessToken,
        ClaimsPrincipal ingress,
        IServiceProvider services,
        string expectedIssuer,
        string expectedAudience,
        string expectedAuthorizedParty,
        bool requireOrganizationMembership,
        string? requiredResourceRole,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accessToken);
        ArgumentNullException.ThrowIfNull(ingress);
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedIssuer);
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedAudience);
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedAuthorizedParty);
        return ValidateDelegatedIdentityCoreAsync(
            accessToken,
            ingress,
            services,
            expectedIssuer,
            expectedAudience,
            expectedAuthorizedParty,
            requireOrganizationMembership,
            requiredResourceRole,
            cancellationToken);
    }

    /// <summary>Requires exactly one validated organization identifier, including Keycloak's object-map claim.</summary>
    /// <param name="principal">The authenticated principal.</param>
    /// <returns>True only for exactly one canonical organization UUID.</returns>
    public static bool HasSingleOrganization(ClaimsPrincipal principal)
    {
        ArgumentNullException.ThrowIfNull(principal);
        if (OrganizationIdsFromPrincipal(principal).Length == 1)
        {
            return true;
        }

        try
        {
            return principal.GetOrganizations().Count == 1;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static async ValueTask ValidateDelegatedIdentityCoreAsync(
        string accessToken,
        ClaimsPrincipal ingress,
        IServiceProvider services,
        string expectedIssuer,
        string expectedAudience,
        string expectedAuthorizedParty,
        bool requireOrganizationMembership,
        string? requiredResourceRole,
        CancellationToken cancellationToken)
    {
        var validator = services.GetRequiredService<CommerceDelegatedTokenValidator>();
        await validator.ValidateAsync(accessToken, cancellationToken).ConfigureAwait(false);

        var issuer = expectedIssuer.TrimEnd('/');
        var ingressSubject = SingleClaim(ingress, "sub")
            ?? throw new InvalidOperationException("Delegated identity continuity requires one ingress subject.");
        var ingressIssuer = SingleClaim(ingress, "iss")
            ?? throw new InvalidOperationException("Delegated identity continuity requires one ingress issuer.");
        if (!string.Equals(ingressIssuer.TrimEnd('/'), issuer, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("The ingress issuer does not match the exchange realm.");
        }

        var payload = ReadJwtPayload(accessToken);
        try
        {
            RequireExactString(payload, "iss", issuer);
            RequireExactString(payload, "sub", ingressSubject);
            RequireExactString(payload, "azp", expectedAuthorizedParty);
            RequireTokenType(payload);
            RequireLifetime(payload);
            RequireDelegatedAudience(payload, expectedAudience);
            if (requiredResourceRole is not null)
            {
                RequireResourceRole(payload, expectedAudience, requiredResourceRole);
            }

            if (requireOrganizationMembership)
            {
                RequirePreservedOrganization(payload, ingress);
            }
        }
        finally
        {
            payload.Dispose();
        }
    }

    private static string[] OrganizationIdsFromPrincipal(ClaimsPrincipal principal)
    {
        var value = principal.FindFirst("organization")?.Value;
        if (string.IsNullOrWhiteSpace(value))
        {
            return [];
        }

        try
        {
            using var document = JsonDocument.Parse(value);
            return OrganizationIds(document.RootElement);
        }
        catch (JsonException)
        {
            return Guid.TryParseExact(value, "D", out var id) ? [id.ToString("D")] : [];
        }
    }

    /// <summary>Requires at least one unique, nonblank internal client id.</summary>
    /// <param name="options">The host identity settings.</param>
    /// <returns>The validated internal client ids.</returns>
    /// <exception cref="InvalidOperationException">The allowlist is empty, blank or duplicated.</exception>
#pragma warning disable SA1202 // Internal composition API intentionally follows private helpers.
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

#pragma warning restore SA1202

    internal static HttpContext RequireValidatedContext(IHttpContextAccessor accessor)
    {
        ArgumentNullException.ThrowIfNull(accessor);
        var http = accessor.HttpContext ?? throw new InvalidOperationException("A validated commerce request is required.");
        return http.User.Identity?.IsAuthenticated == true
            ? http
            : throw new UnauthorizedAccessException("The request has no validated principal.");
    }

    private static bool IsProtectedAudience(string value) =>
        string.Equals(value, CustomerGatewayAudience, StringComparison.Ordinal)
        || string.Equals(value, AdminGatewayAudience, StringComparison.Ordinal)
        || string.Equals(value, CommerceCustomerGatewayAudience, StringComparison.Ordinal)
        || string.Equals(value, CommerceAdminGatewayAudience, StringComparison.Ordinal)
        || string.Equals(value, OrdersHttpAudience, StringComparison.Ordinal)
        || string.Equals(value, OrdersGrpcAudience, StringComparison.Ordinal)
        || string.Equals(value, LicensingGrpcAudience, StringComparison.Ordinal);

    private static bool HasFixtureEdgeAudience(string expectedAudience, IEnumerable<string> audiences)
    {
        var hasExpected = false;
        foreach (var candidate in audiences)
        {
            if (string.Equals(candidate, expectedAudience, StringComparison.Ordinal))
            {
                hasExpected = true;
            }
            else if (!string.Equals(candidate, OrdersHttpAudience, StringComparison.Ordinal)
                && IsProtectedAudience(candidate))
            {
                return false;
            }
        }

        return hasExpected;
    }

    private static bool HasExactProtectedAudience(string expectedAudience, IEnumerable<string> audiences)
    {
        var hasExpected = false;
        foreach (var candidate in audiences)
        {
            if (string.Equals(candidate, expectedAudience, StringComparison.Ordinal))
            {
                hasExpected = true;
            }
            else if (IsProtectedAudience(candidate))
            {
                return false;
            }
        }

        return hasExpected;
    }

    private static KeycloakServiceOptions Keycloak(
        CommerceAuthOptions options,
        string audience,
        CommerceIdentityBoundary boundary) => new()
        {
            ServerUrl = boundary.ServerUrl,
            Realm = boundary.Realm,
            Audience = audience,
            PublicIssuer = boundary.Issuer,
            Transport = options.Transport,
        };

    private static void AddStaffPolicies(AuthorizationBuilder authorization, string resource, bool requireAssurance)
    {
        _ = authorization.AddPolicy(OrdersReadPolicy, policy =>
            StaffPolicy(policy, resource, OrdersReadPermission, requireAssurance));
        _ = authorization.AddPolicy(OrdersDecidePolicy, policy =>
            StaffPolicy(policy, resource, OrdersDecidePermission, requireAssurance));
        _ = authorization.AddPolicy(PlacementRecordPolicy, policy =>
            StaffPolicy(policy, resource, PlacementRecordPermission, requireAssurance));
    }

    private static void StaffPolicy(
        AuthorizationPolicyBuilder policy,
        string resource,
        string role,
        bool requireAssurance)
    {
        _ = policy.RequireAuthenticatedUser().RequireClientRoles(resource, role);
        if (requireAssurance)
        {
            _ = policy.RequireKeycloakAssurance("2", TimeSpan.FromMinutes(5));
        }
    }

    private static void AddOrdersAuthorizationServer(IServiceCollection services, CommerceAuthOptions options)
    {
        // Select both the saved token and UMA server from the endpoint's policy, never a request header.
        static bool IsAdmin(HttpContext? context)
        {
            return context?.GetEndpoint()?.Metadata.GetOrderedMetadata<IAuthorizeData>()
                .Any(static data => string.Equals(data.Policy, OrdersReadPolicy, StringComparison.Ordinal)
                    || string.Equals(data.Policy, OrdersDecidePolicy, StringComparison.Ordinal)
                    || string.Equals(data.Policy, PlacementRecordPolicy, StringComparison.Ordinal)) == true;
        }

        _ = services.AddHttpContextAccessor();
        _ = services.AddAuthentication(CommerceCustomerHttpAuthenticationScheme)
            .AddPolicyScheme(OrdersHttpAuthenticationScheme, displayName: null, scheme =>
                scheme.ForwardDefaultSelector = context => IsAdmin(context)
                    ? CommerceAdminHttpAuthenticationScheme
                    : CommerceCustomerHttpAuthenticationScheme);
        var admin = options.AdminBoundary;
        var adminRealm = CommerceIdentityBoundary.DeriveIssuer(admin.ServerUrl, admin.Realm).AbsoluteUri.TrimEnd('/') + "/";
        _ = services.AddFoundationKeycloakAuthorization(Keycloak(options, OrdersHttpAudience, options.CustomerBoundary))
            .ConfigureHttpClient((provider, client) =>
            {
                if (IsAdmin(provider.GetRequiredService<IHttpContextAccessor>().HttpContext))
                {
                    client.BaseAddress = new Uri(adminRealm);
                }
            });
    }

    private static void AddOrdersStaffPolicies(AuthorizationBuilder authorization)
    {
        _ = authorization.AddPolicy(OrdersReadPolicy, policy => policy
            .AddAuthenticationSchemes(CommerceAdminHttpAuthenticationScheme)
            .RequireAuthenticatedUser()
            .RequireClientRoles(OrdersHttpAudience, OrdersReadPermission)
            .RequireKeycloakAuthorizedParty(AdminEdgeClientId));
        _ = authorization.AddPolicy(OrdersDecidePolicy, policy => policy
            .AddAuthenticationSchemes(CommerceAdminHttpAuthenticationScheme)
            .RequireAuthenticatedUser()
            .RequireClientRoles(OrdersHttpAudience, OrdersDecidePermission)
            .RequireKeycloakAuthorizedParty(AdminEdgeClientId));
        _ = authorization.AddPolicy(PlacementRecordPolicy, policy => policy
            .AddAuthenticationSchemes(CommerceAdminHttpAuthenticationScheme)
            .RequireAuthenticatedUser()
            .RequireClientRoles(OrdersHttpAudience, PlacementRecordPermission)
            .RequireKeycloakAuthorizedParty(AdminEdgeClientId));
    }

    private static void AddIssuerBoundJwtScheme(
        IServiceCollection services,
        string scheme,
        CommerceIdentityBoundary boundary,
        string audience,
        IdentityTransport transport)
    {
        var issuer = boundary.Issuer.AbsoluteUri.TrimEnd('/');
        var realmUrl = boundary.ServerUrl.AbsoluteUri.TrimEnd('/')
            + "/realms/" + Uri.EscapeDataString(boundary.Realm);
        _ = services.AddAuthentication().AddJwtBearer(scheme, jwt =>
        {
            jwt.Authority = issuer;
            jwt.MetadataAddress = realmUrl + "/.well-known/openid-configuration";
            jwt.RequireHttpsMetadata = transport == IdentityTransport.Https;
            jwt.MapInboundClaims = false;
            jwt.SaveToken = true;
            jwt.IncludeErrorDetails = false;
            jwt.BackchannelTimeout = TimeSpan.FromSeconds(10);
            jwt.BackchannelHttpHandler = new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false };
            jwt.TokenValidationParameters.ValidIssuer = issuer;
            jwt.TokenValidationParameters.ValidAudience = audience;
            jwt.TokenValidationParameters.AudienceValidator = (audiences, _, _) =>
                HasExactProtectedAudience(audience, audiences);
            jwt.TokenValidationParameters.IssuerValidator = (candidate, _, _) =>
                string.Equals(candidate, issuer, StringComparison.Ordinal)
                    ? candidate
                    : throw new SecurityTokenInvalidIssuerException("The token issuer does not match the configured issuer boundary.");
            jwt.TokenValidationParameters.ValidateIssuer = true;
            jwt.TokenValidationParameters.ValidateAudience = true;
            jwt.TokenValidationParameters.ValidateLifetime = true;
            jwt.TokenValidationParameters.RequireSignedTokens = true;
            jwt.TokenValidationParameters.RequireExpirationTime = true;
            jwt.TokenValidationParameters.ClockSkew = TimeSpan.FromSeconds(30);
            jwt.Events = new JwtBearerEvents
            {
                OnChallenge = context =>
                {
                    if (AppendPrivateRpcDenialTrailer(context.HttpContext, CommerceErrorCodes.Unauthenticated))
                    {
                        context.HandleResponse();
                    }

                    return Task.CompletedTask;
                },
                OnForbidden = context =>
                {
                    _ = AppendPrivateRpcDenialTrailer(context.HttpContext, CommerceErrorCodes.Forbidden);
                    return Task.CompletedTask;
                },
            };
        });
    }

    private static bool AppendPrivateRpcDenialTrailer(HttpContext context, string code)
    {
        var path = context.Request.Path.Value;
        if (path is null
            || (!path.Contains("teck.cloud.commerce.orders.v2", StringComparison.Ordinal)
                && !path.Contains("teck.cloud.commerce.licensing.v2", StringComparison.Ordinal))
            || !context.Response.SupportsTrailers())
        {
            return false;
        }

        // A private RPC auth denial must be a gRPC error response; an HTTP 401/403
        // is mapped by the client without exposing the stable commerce trailer.
        context.Response.StatusCode = StatusCodes.Status200OK;
        context.Response.ContentType = "application/grpc";
        var grpcStatus = string.Equals(code, CommerceErrorCodes.Unauthenticated, StringComparison.Ordinal)
            ? "16"
            : "7";
        context.Response.AppendTrailer("grpc-status", grpcStatus);
        context.Response.AppendTrailer("grpc-message", string.Empty);
        context.Response.AppendTrailer(CommerceRpc.ErrorTrailer, code);
        return true;
    }

    private static void EnforceEdgeIngressValidation(
        IServiceCollection services,
        string audience,
        string webClientId,
        bool enableScalarClient,
        string? environmentName)
    {
        var fixtureProfile = IsTestingFixture(environmentName);
        _ = services.Configure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, options =>
        {
            // The Orders audience is only an exchange target. An ingress credential carries exactly its
            // edge audience plus any non-Commerce audience; an additional protected Commerce audience is
            // never a variant of the same principal. The disposable Keycloak fixture's realm roles scope
            // resolves the Orders HTTP resource onto real direct-grant tokens, so only Testing permits
            // that one exchange-target audience as a documented fixture artifact.
            options.TokenValidationParameters.AudienceValidator = (audiences, _, _) =>
                fixtureProfile
                    ? HasFixtureEdgeAudience(audience, audiences)
                    : HasExactProtectedAudience(audience, audiences);
            var existing = options.Events.OnTokenValidated;
            options.Events.OnTokenValidated = async context =>
            {
                if (existing is not null)
                {
                    await existing(context).ConfigureAwait(false);
                }

                if (context.Result?.Failure is not null)
                {
                    return;
                }

                var identities = context.Principal?.Identities
                    .Where(static identity => identity.IsAuthenticated)
                    .Take(2)
                    .ToArray() ?? [];
                var claims = context.Principal?.FindAll("azp").Take(2).ToArray() ?? [];
                var subjects = context.Principal?.FindAll("sub").Take(2).ToArray() ?? [];
                if (identities.Length != 1
                    || claims.Length != 1
                    || !identities[0].HasClaim(claims[0].Type, claims[0].Value)
                    || !(string.Equals(claims[0].Value, webClientId, StringComparison.Ordinal)
                        || (enableScalarClient && string.Equals(claims[0].Value, webClientId + "-scalar", StringComparison.Ordinal)))
                    || subjects.Length != 1
                    || string.IsNullOrWhiteSpace(subjects[0].Value)
                    || !identities[0].HasClaim(subjects[0].Type, subjects[0].Value))
                {
                    context.Fail("The ingress token is not the configured realm access token for the web client.");
                }
            };
        });
    }

    private static bool IsTestingFixture(string? environmentName) =>
        string.Equals(environmentName, "Testing", StringComparison.OrdinalIgnoreCase);

    private static void AddDelegatedTokenValidation(IServiceCollection services, string scheme)
    {
        services.TryAddSingleton(provider => new CommerceDelegatedTokenValidator(
            provider.GetRequiredService<IOptionsMonitor<JwtBearerOptions>>(),
            scheme));
    }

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

    private static bool HasClientRoles(AuthorizationHandlerContext context, string resource, string[] roles)
    {
        var identities = context.User.Identities.Where(identity => identity.IsAuthenticated).Take(2).ToArray();
        var claims = context.User.FindAll("resource_access").Take(2).ToArray();
        try
        {
            if (identities.Length != 1 || claims.Length != 1
                || JsonNode.Parse(claims[0].Value) is not JsonObject root
                || root[resource] is not JsonObject client
                || client["roles"] is not JsonArray granted)
            {
                context.Fail();
                return false;
            }

            var grantedRoles = granted
                .Select(static role => role?.GetValue<string>())
                .OfType<string>()
                .ToHashSet(StringComparer.Ordinal);
            if (roles.All(grantedRoles.Contains))
            {
                return true;
            }
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            // Malformed resource-access claims cannot authorize any role.
        }

        context.Fail();
        return false;
    }

    private static string? SingleClaim(ClaimsPrincipal principal, string type)
    {
        var claims = principal.FindAll(type).Take(2).ToArray();
        return claims.Length == 1 && !string.IsNullOrWhiteSpace(claims[0].Value) ? claims[0].Value : null;
    }

    private static JsonDocument ReadJwtPayload(string accessToken)
    {
        var parts = accessToken.Split('.');
        if (parts.Length != 3)
        {
            throw new InvalidOperationException("The exchanged token is not a JWT.");
        }

        var encoded = parts[1].Replace('-', '+').Replace('_', '/');
        encoded = encoded.PadRight(encoded.Length + ((4 - (encoded.Length % 4)) % 4), '=');
        try
        {
            return JsonDocument.Parse(Convert.FromBase64String(encoded));
        }
        catch (Exception exception) when (exception is FormatException or JsonException)
        {
            throw new InvalidOperationException("The exchanged token payload is malformed.", exception);
        }
    }

    private static void RequireExactString(JsonDocument payload, string claim, string expected) =>
        _ = payload.RootElement.TryGetProperty(claim, out var value)
            && value.ValueKind == JsonValueKind.String
            && string.Equals(value.GetString(), expected, StringComparison.Ordinal)
            ? true
            : throw new InvalidOperationException("The exchanged token did not preserve the " + claim + " continuity component.");

    private static void RequireTokenType(JsonDocument payload)
    {
        if (payload.RootElement.TryGetProperty("typ", out var type)
            && (type.ValueKind != JsonValueKind.String
                || !string.Equals(type.GetString(), "Bearer", StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException("The exchanged token is not an access token.");
        }
    }

    private static void RequireLifetime(JsonDocument payload)
    {
        var now = DateTimeOffset.UtcNow;
        if (!payload.RootElement.TryGetProperty("exp", out var expiry)
            || expiry.ValueKind != JsonValueKind.Number
            || !expiry.TryGetInt64(out var expiresAt)
            || DateTimeOffset.FromUnixTimeSeconds(expiresAt) <= now.AddSeconds(-30))
        {
            throw new InvalidOperationException("The exchanged token has no valid lifetime.");
        }

        if (payload.RootElement.TryGetProperty("nbf", out var notBefore)
            && (notBefore.ValueKind != JsonValueKind.Number
                || !notBefore.TryGetInt64(out var startsAt)
                || DateTimeOffset.FromUnixTimeSeconds(startsAt) > now.AddSeconds(30)))
        {
            throw new InvalidOperationException("The exchanged token is not yet valid.");
        }
    }

    private static void RequireDelegatedAudience(JsonDocument payload, string expectedAudience)
    {
        if (!payload.RootElement.TryGetProperty("aud", out var audience))
        {
            throw new InvalidOperationException("The exchanged token has no audience.");
        }

#pragma warning disable IDE0072 // Only string and array values are audiences; every other JSON kind is rejected below.
        string[] audiences = audience.ValueKind switch
        {
            JsonValueKind.String => [audience.GetString() ?? string.Empty],
            JsonValueKind.Array => [.. audience.EnumerateArray().Select(static value => value.GetString()).OfType<string>()],
            _ => [],
        };
#pragma warning restore IDE0072

        if (!audiences.Contains(expectedAudience, StringComparer.Ordinal)
            || audiences.Any(value => IsProtectedAudience(value)
                && !string.Equals(value, expectedAudience, StringComparison.Ordinal)))
        {
            throw new InvalidOperationException("The exchanged token audience is not the single delegated Commerce audience.");
        }
    }

    private static void RequireResourceRole(JsonDocument payload, string resource, string role)
    {
        if (!payload.RootElement.TryGetProperty("resource_access", out var access)
            || access.ValueKind != JsonValueKind.Object
            || !access.TryGetProperty(resource, out var client)
            || client.ValueKind != JsonValueKind.Object
            || !client.TryGetProperty("roles", out var roles)
            || roles.ValueKind != JsonValueKind.Array
            || !roles.EnumerateArray().Any(value =>
                value.ValueKind == JsonValueKind.String
                && string.Equals(value.GetString(), role, StringComparison.Ordinal)))
        {
            throw new InvalidOperationException("The exchanged token is missing the required delegated client role.");
        }
    }

    private static void RequirePreservedOrganization(JsonDocument payload, ClaimsPrincipal ingress)
    {
        var ingressOrganization = SingleOrganizationId(ingress);
        var exchangedOrganizations = OrganizationIds(payload.RootElement);
        if (exchangedOrganizations.Length != 1
            || !string.Equals(exchangedOrganizations[0], ingressOrganization, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("The exchanged token did not preserve the validated organization.");
        }
    }

    private static string[] OrganizationIds(JsonElement payload)
    {
        if (!payload.TryGetProperty("organization", out var organization))
        {
            return [];
        }

#pragma warning disable IDE0072, SA1413 // Only the documented Keycloak claim shapes are accepted.
        return organization.ValueKind switch
        {
            JsonValueKind.Object => [.. organization.EnumerateObject()
                .Select(static property => OrganizationId(property.Value))
                .OfType<string>()
                .Distinct(StringComparer.Ordinal)],
            JsonValueKind.Array => [.. organization.EnumerateArray()
                .Select(static value => OrganizationId(value))
                .OfType<string>()
                .Distinct(StringComparer.Ordinal)],
            JsonValueKind.String when Guid.TryParseExact(organization.GetString(), "D", out var id) => [id.ToString("D")],
            _ => [],
        };
#pragma warning restore IDE0072, SA1413
    }

    private static string? OrganizationId(JsonElement value) =>
        value.ValueKind == JsonValueKind.Object
        && value.TryGetProperty("id", out var id)
        && id.ValueKind == JsonValueKind.String
        && Guid.TryParseExact(id.GetString(), "D", out var parsed)
            ? parsed.ToString("D")
            : null;

    private static string SingleOrganizationId(ClaimsPrincipal principal)
    {
        try
        {
            var organizations = principal.GetOrganizations();
            return organizations.Count == 1 && Guid.TryParseExact(organizations[0].Id, "D", out var parsed)
                ? parsed.ToString("D")
                : throw new InvalidOperationException("Exactly one validated organization UUID is required.");
        }
        catch (JsonException exception)
        {
            throw new InvalidOperationException("The organization membership claim is malformed.", exception);
        }
    }

    private static string? NullIfBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

    /// <summary>Validates a delegated token against the registered issuer-bound scheme and its JwtBearer metadata.</summary>
    internal sealed class CommerceDelegatedTokenValidator
    {
        private readonly IOptionsMonitor<JwtBearerOptions> _options;
        private readonly string _scheme;

        internal CommerceDelegatedTokenValidator(IOptionsMonitor<JwtBearerOptions> options, string scheme)
        {
            _options = options;
            _scheme = scheme;
        }

        internal async ValueTask ValidateAsync(string accessToken, CancellationToken cancellationToken)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(accessToken);
            var bearer = _options.Get(_scheme);
            var manager = bearer.ConfigurationManager
                ?? throw new InvalidOperationException("Delegated token validation requires the configured issuer metadata.");
            var configuration = await ReadConfigurationAsync(manager, cancellationToken).ConfigureAwait(false);

            var parameters = bearer.TokenValidationParameters.Clone();
            parameters.IssuerSigningKeys = configuration.SigningKeys;
            parameters.ValidateIssuerSigningKey = true;
            if (manager is BaseConfigurationManager baseManager)
            {
                parameters.ConfigurationManager = baseManager;
            }

            var handler = bearer.TokenHandlers.Count > 0
                ? bearer.TokenHandlers[0]
                : throw new InvalidOperationException("Delegated token validation requires a JwtBearer token handler.");
            TokenValidationResult result;
            try
            {
                result = await handler.ValidateTokenAsync(accessToken, parameters).ConfigureAwait(false);
            }
            catch (Exception error) when (error is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                throw new InvalidOperationException("The exchanged token failed cryptographic validation.", error);
            }

            if (!result.IsValid)
            {
                throw new InvalidOperationException("The exchanged token failed cryptographic validation.", result.Exception);
            }
        }

        private static async ValueTask<OpenIdConnectConfiguration> ReadConfigurationAsync(
            IConfigurationManager<OpenIdConnectConfiguration> manager,
            CancellationToken cancellationToken)
        {
            try
            {
                return await manager.GetConfigurationAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception error) when (error is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                throw new HttpRequestException("The delegated token issuer metadata is unavailable.", error);
            }
        }
    }
}
