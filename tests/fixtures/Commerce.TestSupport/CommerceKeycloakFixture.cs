#pragma warning disable MA0051, SA1202
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Images;
using DotNet.Testcontainers.Networks;
using Identity.Protocol;
using Teck.Cloud.AppHost;
using Teck.Cloud.Commerce.Contracts;
using Testcontainers.Keycloak;
using Testcontainers.PostgreSql;
using Xunit;

namespace Commerce.TestSupport;

/// <summary>Disposable Keycloak with the production realm plus test-only commerce principals.</summary>
public sealed class CommerceKeycloakFixture : IAsyncLifetime
{
    private const string Realm = "teck-local";
    private const string SecondRealm = "commerce-customer";
    private const string SecondRealmStorefrontUser = "commerce-second-realm-storefront";
    private const string SecondRealmStaffUser = "commerce-second-realm-staff";
    private const string CustomerLoginClient = "storefront";
    private const string AdminLoginClient = "admin";
    private const string WrongClient = "commerce-wrong-client";

    private const string WrongOrdersClient = "commerce-wrong-orders-client";

    private const string WrongLicensingClient = "commerce-wrong-licensing-client";
    private static readonly string[] CommerceRoles =
    [
        "CommerceOrdersRead",
        "CommerceOrdersDecide",
        "CommercePlacementRecord",
    ];

    private readonly string _adminPassword = RandomNumberGenerator.GetHexString(48);
    private readonly string _userPassword = RandomNumberGenerator.GetHexString(48);
    private readonly string _secondRealmOrdersWorkloadSecret = RandomNumberGenerator.GetHexString(48);
    private readonly string _secondRealmLicensingWorkloadSecret = RandomNumberGenerator.GetHexString(48);
    private readonly string _wrongOrdersClientSecret = RandomNumberGenerator.GetHexString(48);
    private readonly string _wrongLicensingClientSecret = RandomNumberGenerator.GetHexString(48);
    private readonly KeycloakFixtureImage _image;
    private readonly KeycloakContainer _container;
    private readonly PostgreSqlContainer _database;
    private readonly INetwork _network = new NetworkBuilder().Build();
    private readonly HttpClient _http = new(new SocketsHttpHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(30) };
    private readonly Dictionary<string, string> _usernames = [with(StringComparer.Ordinal)];
    private DateTimeOffset _adminTokenExpiresAt;

    /// <summary>Initializes a new instance of the <see cref="CommerceKeycloakFixture"/> class from the built theme image.</summary>
    public CommerceKeycloakFixture()
    {
        using var runtime = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Identity", "runtime.json")));
        _image = KeycloakFixtureImage.Resolve(runtime.RootElement);
        var databasePassword = RandomNumberGenerator.GetHexString(48);
        _database = new PostgreSqlBuilder("dhi.io/postgres:18.7-alpine@sha256:8bffc47fc01fbad9a7346bb6ec483363bbf1731bf21e2981e4f18630a10bac75")
            .WithNetwork(_network)
            .WithNetworkAliases("commerce-identity-db")
            .WithDatabase("keycloak")
            .WithUsername("identity")
            .WithPassword(databasePassword)
            .Build();
        var builder = new KeycloakBuilder(_image.Reference)
            .WithPassword(_adminPassword)
            .WithNetwork(_network)
            .WithEnvironment("KC_DB", "postgres")
            .WithEnvironment("KC_DB_URL", "jdbc:postgresql://commerce-identity-db:5432/keycloak")
            .WithEnvironment("KC_DB_USERNAME", "identity")
            .WithEnvironment("KC_DB_PASSWORD", databasePassword)
            .WithEnvironment("KC_HTTP_ENABLED", "true")
            .WithEnvironment("KC_HOSTNAME_STRICT", "false")
            .WithEnvironment("TECK_CUSTOMER_GATEWAY_SECRET", CustomerGatewayClientSecret)
            .WithEnvironment("TECK_ADMIN_GATEWAY_SECRET", AdminGatewayClientSecret)
            .WithEnvironment("TECK_TENANT_READER_SECRET", TenantReaderSecret)
            .WithResourceMapping(
                Encoding.UTF8.GetBytes(LocalIdentityRealm.Create(Path.Combine(AppContext.BaseDirectory, "Identity"))),
                FilePath.Of("/usr/share/keycloak/data/import/" + LocalIdentityRealm.FileName));
        if (runtime.RootElement.TryGetProperty("optimized", out var optimized) && optimized.GetBoolean())
        {
            builder = builder.WithCommand(new OverwriteEnumerable<string>(["start", "--optimized", "--import-realm"]));
        }

        if (_image.IsLocal)
        {
            builder = builder.WithDockerEndpoint(TestcontainersSettings.OS.DockerEndpointAuthConfig)
                .WithImagePullPolicy(PullPolicy.Never);
        }

        _container = builder.Build();
    }

    /// <summary>Gets the disposable server base address.</summary>
    public Uri ServerUrl => new(_container.GetBaseAddress());

    /// <summary>Gets the canonical issuer minted into access tokens.</summary>
    public Uri Issuer => new(ServerUrl, "realms/" + Realm);

    /// <summary>Gets the disposable realm token endpoint.</summary>
    public Uri TokenEndpoint => new(new Uri(_container.GetBaseAddress()), "realms/" + Realm + "/protocol/openid-connect/token");

    /// <summary>Gets the second realm's canonical issuer.</summary>
    public Uri SecondRealmIssuer => new(ServerUrl, "realms/" + SecondRealm);

    /// <summary>Gets the second realm's access-token endpoint.</summary>
    public Uri SecondRealmTokenEndpoint => new(new Uri(_container.GetBaseAddress()), "realms/" + SecondRealm + "/protocol/openid-connect/token");

    /// <summary>Gets the confidential customer edge client identifier used for delegation.</summary>
    public string CustomerEdgeClientId { get; } = "commerce-customer-gateway";

    /// <summary>Gets the confidential customer edge client secret used for delegation.</summary>
    public string CustomerEdgeClientSecret { get; } = RandomNumberGenerator.GetHexString(48);

    /// <summary>Gets the confidential admin edge client identifier used for delegation.</summary>
    public string AdminEdgeClientId { get; } = "commerce-admin-gateway";

    /// <summary>Gets the confidential admin edge client secret used for delegation.</summary>
    public string AdminEdgeClientSecret { get; } = RandomNumberGenerator.GetHexString(48);

    /// <summary>Gets the Orders workload client identifier that calls the private Licensing RPCs.</summary>
    public string OrdersWorkloadClientId { get; } = CommerceAuth.OrdersWorkloadClientId;

    /// <summary>Gets the Orders workload client secret.</summary>
    public string OrdersWorkloadClientSecret { get; } = RandomNumberGenerator.GetHexString(48);

    /// <summary>Gets the Licensing workload client identifier that calls the private Orders RPC.</summary>
    public string LicensingWorkloadClientId { get; } = CommerceAuth.LicensingWorkloadClientId;

    /// <summary>Gets the Licensing workload client identifier used by the Licensing host for its Orders client.</summary>
    public string LicensingClientId => LicensingWorkloadClientId;

    /// <summary>Gets the Licensing workload client secret.</summary>
    public string InternalClientSecret { get; } = RandomNumberGenerator.GetHexString(48);

    /// <summary>Gets the customer edge client identifier used by the real outbound exchange.</summary>
    public string CustomerGatewayClientId => CustomerEdgeClientId;

    /// <summary>Gets the customer edge client secret used by the real outbound exchange.</summary>
    public string CustomerGatewayClientSecret => CustomerEdgeClientSecret;

    /// <summary>Gets the admin edge client identifier used by the real outbound exchange.</summary>
    public string AdminGatewayClientId => AdminEdgeClientId;

    /// <summary>Gets the admin edge client secret used by the real outbound exchange.</summary>
    public string AdminGatewayClientSecret => AdminEdgeClientSecret;

    /// <summary>Gets the test-only least-privileged tenant directory reader secret.</summary>
    public string TenantReaderSecret { get; } = RandomNumberGenerator.GetHexString(48);

    /// <summary>Gets the direct-grant client that mints customer tokens.</summary>
    public string CustomerLoginClientId { get; } = CustomerLoginClient;

    /// <summary>Gets the direct-grant client that mints staff tokens.</summary>
    public string AdminLoginClientId { get; } = AdminLoginClient;

    /// <summary>Gets a realm client that holds the internal roles but is not a designated commerce client.</summary>
    public string WrongClientId { get; } = WrongClient;

    /// <summary>Gets the untrusted service-account secret used to prove client allowlisting.</summary>
    public string WrongClientSecret { get; } = RandomNumberGenerator.GetHexString(48);

    /// <summary>Gets customer A in tenant one.</summary>
    public CustomerAccount CustomerA { get; private set; } = new(Guid.Empty, string.Empty);

    /// <summary>Gets customer B in tenant one.</summary>
    public CustomerAccount CustomerB { get; private set; } = new(Guid.Empty, string.Empty);

    /// <summary>Gets customer C in tenant two.</summary>
    public CustomerAccount CustomerC { get; private set; } = new(Guid.Empty, string.Empty);

    /// <summary>Gets a tenant-one customer without the commerce permission.</summary>
    public CustomerAccount CustomerWithoutCommercePermission { get; private set; } = new(Guid.Empty, string.Empty);

    /// <summary>Gets a tenant member with both client roles but no Keycloak resource policy grant.</summary>
    public CustomerAccount CustomerResourceDenied { get; private set; } = new(Guid.Empty, string.Empty);

    /// <summary>Gets the full staff principal allowed to read, decide and record evidence.</summary>
    public StaffAccount StaffFull { get; private set; } = new(string.Empty, string.Empty);

    /// <summary>Gets the read-only staff principal.</summary>
    public StaffAccount StaffReadOnly { get; private set; } = new(string.Empty, string.Empty);

    /// <summary>Gets a staff principal that only carries the decision role.</summary>
    public StaffAccount StaffDecideOnly { get; private set; } = new(string.Empty, string.Empty);

    /// <summary>Gets a staff principal that only carries the placement-evidence role.</summary>
    public StaffAccount StaffPlacementOnly { get; private set; } = new(string.Empty, string.Empty);

    /// <summary>Gets a staff principal that authenticates with no staff role.</summary>
    public StaffAccount StaffNoRoles { get; private set; } = new(string.Empty, string.Empty);

    /// <summary>Gets a staff principal whose operation roles live under the Orders HTTP resource, not the admin gateway.</summary>
    public StaffAccount StaffWrongResource { get; private set; } = new(string.Empty, string.Empty);

    /// <summary>Gets a staff principal with admin-gateway ingress roles and no Orders HTTP role.</summary>
    public StaffAccount StaffIngressOnly { get; private set; } = new(string.Empty, string.Empty);

    /// <summary>Gets tenant one's immutable organization identifier.</summary>
    public Guid TenantOneId { get; private set; }

    /// <summary>Gets tenant two's immutable organization identifier.</summary>
    public Guid TenantTwoId { get; private set; }

    /// <summary>Gets a fixture-owned disabled organization identifier.</summary>
    public Guid DisabledTenantId { get; private set; }

    /// <summary>Gets the tenant one organization alias used for direct-grant selection.</summary>
    public string TenantOneAlias { get; } = "commerce-tenant-one";

    /// <summary>Gets the tenant two organization alias used for direct-grant selection.</summary>
    public string TenantTwoAlias { get; } = "commerce-tenant-two";

    /// <summary>Gets the gate serializing the optional monolith stack attached by an external test extension.</summary>
    internal SemaphoreSlim StackGate { get; } = new(1, 1);

    /// <summary>Gets or sets an externally owned stack disposed with this fixture.</summary>
    internal IAsyncDisposable? AttachedStack { get; set; }

    /// <summary>Creates one disposable organization for an isolated discovery test.</summary>
    /// <param name="alias">The unique organization alias.</param>
    /// <param name="name">The canonical organization display name.</param>
    /// <param name="enabled">Whether the organization is active.</param>
    /// <param name="cancellationToken">Operation cancellation.</param>
    /// <returns>The immutable organization identifier.</returns>
    /// <exception cref="InvalidOperationException">Keycloak omitted the created organization location.</exception>
    public async Task<Guid> CreateDisposableOrganizationAsync(
        string alias,
        string name,
        bool enabled = true,
        CancellationToken cancellationToken = default)
    {
        await EnsureAdminTokenAsync(cancellationToken).ConfigureAwait(false);
        var body = new JsonObject { ["name"] = name, ["alias"] = alias, ["enabled"] = enabled };
        using var content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        using var response = await _http.PostAsync(AdminUri("organizations"), content, cancellationToken).ConfigureAwait(false);
        _ = response.EnsureSuccessStatusCode();
        var location = response.Headers.Location ?? throw new InvalidOperationException("Keycloak did not return the organization location.");
        return Guid.Parse(new Uri(AdminUri("organizations"), location).Segments[^1]);
    }

    /// <summary>Deletes one disposable organization created for an isolated test.</summary>
    /// <param name="organizationId">The disposable organization identifier.</param>
    /// <param name="cancellationToken">Operation cancellation.</param>
    /// <returns>The cleanup task.</returns>
    public async Task DeleteDisposableOrganizationAsync(Guid organizationId, CancellationToken cancellationToken = default)
    {
        await EnsureAdminTokenAsync(cancellationToken).ConfigureAwait(false);
        using var response = await _http.DeleteAsync(AdminUri("organizations/" + organizationId.ToString("D")), cancellationToken).ConfigureAwait(false);
        _ = response.EnsureSuccessStatusCode();
    }

    /// <summary>Renames one disposable organization created for an isolated discovery test.</summary>
    /// <param name="organizationId">The disposable organization identifier.</param>
    /// <param name="alias">The organization's unchanged unique alias.</param>
    /// <param name="name">The new canonical display name.</param>
    /// <param name="enabled">Whether the organization remains active.</param>
    /// <param name="cancellationToken">Operation cancellation.</param>
    /// <returns>The rename task.</returns>
    public async Task RenameDisposableOrganizationAsync(
        Guid organizationId,
        string alias,
        string name,
        bool enabled = true,
        CancellationToken cancellationToken = default)
    {
        await EnsureAdminTokenAsync(cancellationToken).ConfigureAwait(false);
        var body = new JsonObject { ["name"] = name, ["alias"] = alias, ["enabled"] = enabled };
        using var content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        using var response = await _http.PutAsync(AdminUri("organizations/" + organizationId.ToString("D")), content, cancellationToken).ConfigureAwait(false);
        _ = response.EnsureSuccessStatusCode();
    }

    /// <inheritdoc/>
    public async ValueTask InitializeAsync()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(4));
        await _network.CreateAsync(deadline.Token).ConfigureAwait(false);
        await _database.StartAsync(deadline.Token).ConfigureAwait(false);
        await _container.StartAsync(deadline.Token).ConfigureAwait(false);
        await _image.VerifyContainerAsync(_container.Id, deadline.Token).ConfigureAwait(false);
        await ProvisionAsync(deadline.Token).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        if (AttachedStack is not null)
        {
            await AttachedStack.DisposeAsync().ConfigureAwait(false);
        }

        StackGate.Dispose();
        _http.Dispose();
        await _container.DisposeAsync().ConfigureAwait(false);
        await _database.DisposeAsync().ConfigureAwait(false);
        await _network.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>Mints a real direct-grant customer token for the account's tenant and subject.</summary>
    /// <param name="account">The authoritative fixture customer.</param>
    /// <param name="cancellationToken">Operation cancellation.</param>
    /// <returns>The token and its canonical account.</returns>
    public async Task<CustomerToken> CustomerTokenAsync(CustomerAccount account, CancellationToken cancellationToken = default)
    {
        var username = _usernames[account.SubjectId];
        var alias = account.TenantId == TenantOneId ? TenantOneAlias : TenantTwoAlias;
        var token = await LoginAsync(CustomerLoginClient, username, "openid organization:" + alias, cancellationToken).ConfigureAwait(false);
        return new CustomerToken(token, account);
    }

    /// <summary>Mints a real tenant-one customer token without the commerce permission.</summary>
    /// <param name="account">The recipient account; its tenant selects the organization.</param>
    /// <param name="cancellationToken">Operation cancellation.</param>
    /// <returns>A token that authenticates but lacks the commerce permission.</returns>
    public Task<string> CustomerTokenWithoutCommercePermissionAsync(CustomerAccount account, CancellationToken cancellationToken = default)
    {
        _ = account;
        return LoginAsync(CustomerLoginClient, _usernames[CustomerWithoutCommercePermission.SubjectId], "openid organization:" + TenantOneAlias, cancellationToken);
    }

    /// <summary>Mints a real staff token for the admin gateway audience.</summary>
    /// <param name="account">The staff principal.</param>
    /// <param name="cancellationToken">Operation cancellation.</param>
    /// <returns>The access token.</returns>
    public Task<string> StaffTokenAsync(StaffAccount account, CancellationToken cancellationToken = default) =>
        LoginAsync(AdminLoginClient, account.Username, scope: null, cancellationToken);

    /// <summary>Mints a real primary-realm staff token for a principal with no staff role.</summary>
    /// <param name="cancellationToken">Operation cancellation.</param>
    /// <returns>An admin-audience access token whose authorized party is the admin web client.</returns>
    public Task<string> StaffTokenWithoutRolesAsync(CancellationToken cancellationToken = default) =>
        LoginAsync(AdminLoginClient, StaffNoRoles.Username, scope: null, cancellationToken);

    /// <summary>Mints a real primary-realm staff token whose operation roles are under the wrong resource bucket.</summary>
    /// <param name="cancellationToken">Operation cancellation.</param>
    /// <returns>An admin-audience token with no role in the admin gateway resource.</returns>
    public Task<string> StaffTokenWrongResourceAsync(CancellationToken cancellationToken = default) =>
        LoginAsync(AdminLoginClient, StaffWrongResource.Username, scope: null, cancellationToken);

    /// <summary>Mints a real primary-realm staff token with ingress roles but no Orders HTTP resource role.</summary>
    /// <param name="cancellationToken">Operation cancellation.</param>
    /// <returns>An admin-audience token whose Orders HTTP bucket is empty.</returns>
    public Task<string> StaffTokenIngressOnlyAsync(CancellationToken cancellationToken = default) =>
        LoginAsync(AdminLoginClient, StaffIngressOnly.Username, scope: null, cancellationToken);

    /// <summary>Mints a real signed direct-grant token from the unrelated second realm.</summary>
    /// <remarks>
    /// The principal is the second realm's fixture-only <c lang="text">storefront</c> client and a user with no
    /// realm or client roles. The realm also holds otherwise-valid staff and workload profiles used
    /// to isolate issuer mismatch from claim mismatch.
    /// </remarks>
    /// <param name="cancellationToken">Operation cancellation.</param>
    /// <returns>The second realm access token.</returns>
    public Task<string> SecondRealmStorefrontTokenAsync(CancellationToken cancellationToken = default) =>
        LoginAsync(SecondRealmTokenEndpoint, CustomerLoginClient, SecondRealmStorefrontUser, scope: null, cancellationToken);

    /// <summary>Mints an otherwise-valid second-realm staff token for the admin-edge audience.</summary>
    /// <remarks>
    /// The token carries the admin-edge audience, authorized party <c lang="text">admin</c> and all
    /// three staff client roles under the <c lang="text">commerce-admin-gateway</c> resource bucket.
    /// A Keycloak direct grant omits the browser-only fresh <c lang="text">auth_time</c> session note, so
    /// only the applicable <c lang="text">acr</c> is asserted by the callers.
    /// </remarks>
    /// <param name="cancellationToken">Operation cancellation.</param>
    /// <returns>A signed second-realm staff token whose only mismatched profile component is the issuer.</returns>
    public Task<string> SecondRealmStaffTokenAsync(CancellationToken cancellationToken = default) =>
        LoginAsync(SecondRealmTokenEndpoint, AdminLoginClient, SecondRealmStaffUser, scope: null, cancellationToken);

    /// <summary>Mints an otherwise-valid second-realm Orders-workload token for the Licensing RPCs.</summary>
    /// <param name="cancellationToken">Operation cancellation.</param>
    /// <returns>A second-realm client-credentials token for <c lang="text">commerce-licensing-grpc</c>.</returns>
    public Task<string> SecondRealmOrdersWorkloadTokenAsync(CancellationToken cancellationToken = default) =>
        ClientCredentialsAsync(
            SecondRealmTokenEndpoint,
            CommerceAuth.OrdersWorkloadClientId,
            _secondRealmOrdersWorkloadSecret,
            CommerceAuth.LicensingGrpcAudience,
            cancellationToken);

    /// <summary>Mints a designated Licensing-workload token with the entitlement permission removed.</summary>
    /// <param name="cancellationToken">Operation cancellation.</param>
    /// <returns>A signed primary-realm service-account token.</returns>
    public Task<string> LicensingWorkloadTokenWithoutEntitlementAsync(CancellationToken cancellationToken = default) =>
        WorkloadTokenWithoutRoleAsync(
            LicensingWorkloadClientId,
            InternalClientSecret,
            CommerceAuth.OrdersGrpcAudience,
            CommerceAuth.OrdersGrpcAudience,
            CommerceAuth.EntitlementCheckPermission,
            cancellationToken);

    /// <summary>Mints a designated Orders-workload token with one Licensing operation permission removed.</summary>
    /// <param name="role">The operation permission to omit.</param>
    /// <param name="cancellationToken">Operation cancellation.</param>
    /// <returns>A signed primary-realm service-account token.</returns>
    public Task<string> OrdersWorkloadTokenWithoutLicenseRoleAsync(string role, CancellationToken cancellationToken = default) =>
        WorkloadTokenWithoutRoleAsync(
            OrdersWorkloadClientId,
            OrdersWorkloadClientSecret,
            CommerceAuth.LicensingGrpcAudience,
            CommerceAuth.LicensingGrpcAudience,
            role,
            cancellationToken);

    private async Task<string> WorkloadTokenWithoutRoleAsync(
        string clientId,
        string clientSecret,
        string resourceClientId,
        string audience,
        string role,
        CancellationToken cancellationToken)
    {
        var clientUuid = await ClientIdAsync(clientId, cancellationToken).ConfigureAwait(false);
        var resourceUuid = await ClientIdAsync(resourceClientId, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            await RemoveServiceAccountClientRoleAsync(clientUuid, resourceUuid, role, cancellationToken).ConfigureAwait(false);
            return await ClientCredentialsAsync(TokenEndpoint, clientId, clientSecret, audience, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            // Cancellation can arrive after Keycloak applied the removal but before the response.
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await AssignServiceAccountClientRoleAsync(clientUuid, resourceUuid, role, cleanup.Token).ConfigureAwait(false);
        }
    }

    /// <summary>Mints an Orders-audience token with the entitlement role but the wrong authorized party.</summary>
    /// <param name="cancellationToken">Operation cancellation.</param>
    /// <returns>A signed primary-realm service-account token.</returns>
    public Task<string> WrongOrdersWorkloadTokenAsync(CancellationToken cancellationToken = default) =>
        ClientCredentialsAsync(TokenEndpoint, WrongOrdersClient, _wrongOrdersClientSecret, CommerceAuth.OrdersGrpcAudience, cancellationToken);

    /// <summary>Mints a Licensing-audience token with both roles but the wrong authorized party.</summary>
    /// <param name="cancellationToken">Operation cancellation.</param>
    /// <returns>A signed primary-realm service-account token.</returns>
    public Task<string> WrongLicensingWorkloadTokenAsync(CancellationToken cancellationToken = default) =>
        ClientCredentialsAsync(TokenEndpoint, WrongLicensingClient, _wrongLicensingClientSecret, CommerceAuth.LicensingGrpcAudience, cancellationToken);

    /// <summary>Mints an otherwise-valid second-realm Licensing-workload token for the Orders RPC.</summary>
    /// <param name="cancellationToken">Operation cancellation.</param>
    /// <returns>A second-realm client-credentials token for <c lang="text">commerce-orders-grpc</c>.</returns>
    public Task<string> SecondRealmLicensingWorkloadTokenAsync(CancellationToken cancellationToken = default) =>
        ClientCredentialsAsync(
            SecondRealmTokenEndpoint,
            CommerceAuth.LicensingWorkloadClientId,
            _secondRealmLicensingWorkloadSecret,
            CommerceAuth.OrdersGrpcAudience,
            cancellationToken);

    internal static SharedSigningKey CreateSharedSigningKey()
    {
        using var rsa = RSA.Create(2048);
        using var certificate = new CertificateRequest(
            "CN=commerce-fixture-shared",
            rsa,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(2));
        return new SharedSigningKey(
            rsa.ExportSubjectPublicKeyInfoPem(),
            rsa.ExportPkcs8PrivateKeyPem(),
            certificate.ExportCertificatePem());
    }

    private async Task ProvisionAsync(CancellationToken cancellationToken)
    {
        await AuthenticateAdminAsync(cancellationToken).ConfigureAwait(false);
        var signingKey = CreateSharedSigningKey();
        await ImportSharedSigningKeyAsync(AdminUri("components"), signingKey, cancellationToken).ConfigureAwait(false);
        await CreateRealmRolesAsync(cancellationToken).ConfigureAwait(false);
        var clients = await CreateClientsAsync(cancellationToken).ConfigureAwait(false);
        await ProvisionTenancyAsync(clients, cancellationToken).ConfigureAwait(false);
        await ProvisionSecondRealmAsync(signingKey, cancellationToken).ConfigureAwait(false);
    }

    private async Task ProvisionSecondRealmAsync(SharedSigningKey signingKey, CancellationToken cancellationToken)
    {
        using var realm = await PostAdminAsync(
            new Uri(new Uri(_container.GetBaseAddress()), "admin/realms"),
            new JsonObject
            {
                ["realm"] = SecondRealm,
                ["enabled"] = true,
                ["displayName"] = "Commerce fixture second realm",
                ["registrationAllowed"] = false,
                ["resetPasswordAllowed"] = false,
                ["loginWithEmailAllowed"] = false,
                ["duplicateEmailsAllowed"] = false,
            },
            cancellationToken).ConfigureAwait(false);
        _ = realm;
        await ImportSharedSigningKeyAsync(SecondRealmAdminUri("components"), signingKey, cancellationToken).ConfigureAwait(false);

        // The audience target is an identifier only: no grants, service account or roles.
        using var audience = await PostSecondRealmAsync(
            "clients",
            ClientDefinition(CommerceAuth.CommerceCustomerGatewayAudience, publicClient: false, directGrants: false, audience: null),
            cancellationToken).ConfigureAwait(false);
        _ = audience;

        // Fixture-only direct grant; production web clients keep the authorization-code flow.
        using var storefront = await PostSecondRealmAsync(
            "clients",
            ClientDefinition(CustomerLoginClient, publicClient: true, directGrants: true, audience: CommerceAuth.CommerceCustomerGatewayAudience, includeOrganization: false),
            cancellationToken).ConfigureAwait(false);
        _ = storefront;

        using var storefrontUser = await PostSecondRealmAsync(
            "users",
            UserDefinition(SecondRealmStorefrontUser),
            cancellationToken).ConfigureAwait(false);
        _ = storefrontUser;

        // The remaining profiles are deliberately claim-correct for their intended Commerce
        // surfaces. Only the issuer is wrong, so a denial cannot be explained by a missing
        // audience, authorized party or resource role.
        await ProvisionSecondRealmStaffAsync(cancellationToken).ConfigureAwait(false);
        await ProvisionSecondRealmWorkloadsAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task ProvisionSecondRealmStaffAsync(CancellationToken cancellationToken)
    {
        using var gateway = await PostSecondRealmAsync(
            "clients",
            ClientDefinition(CommerceAuth.CommerceAdminGatewayAudience, publicClient: false, directGrants: false, audience: null),
            cancellationToken).ConfigureAwait(false);
        _ = gateway;
        var adminGatewayId = await SecondRealmClientIdAsync(CommerceAuth.CommerceAdminGatewayAudience, cancellationToken).ConfigureAwait(false);
        foreach (var role in CommerceRoles)
        {
            await CreateSecondRealmClientRoleAsync(adminGatewayId, role, cancellationToken).ConfigureAwait(false);
        }

        // Fixture-only direct grant; production web clients keep the authorization-code flow.
        using var admin = await PostSecondRealmAsync(
            "clients",
            ClientDefinition(
                AdminLoginClient,
                publicClient: true,
                directGrants: true,
                audience: CommerceAuth.CommerceAdminGatewayAudience,
                includeOrganization: false,
                includeAcr: true),
            cancellationToken).ConfigureAwait(false);
        _ = admin;
        var staffUserId = await CreateSecondRealmUserAsync(SecondRealmStaffUser, cancellationToken).ConfigureAwait(false);
        foreach (var role in CommerceRoles)
        {
            await AssignSecondRealmClientRoleAsync(adminGatewayId, staffUserId, role, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task ProvisionSecondRealmWorkloadsAsync(CancellationToken cancellationToken)
    {
        using var ordersGrpc = await PostSecondRealmAsync(
            "clients",
            ClientDefinition(CommerceAuth.OrdersGrpcAudience, publicClient: false, directGrants: false, audience: null),
            cancellationToken).ConfigureAwait(false);
        _ = ordersGrpc;
        using var licensingGrpc = await PostSecondRealmAsync(
            "clients",
            ClientDefinition(CommerceAuth.LicensingGrpcAudience, publicClient: false, directGrants: false, audience: null),
            cancellationToken).ConfigureAwait(false);
        _ = licensingGrpc;
        var ordersGrpcId = await SecondRealmClientIdAsync(CommerceAuth.OrdersGrpcAudience, cancellationToken).ConfigureAwait(false);
        var licensingGrpcId = await SecondRealmClientIdAsync(CommerceAuth.LicensingGrpcAudience, cancellationToken).ConfigureAwait(false);
        await CreateSecondRealmClientRoleAsync(ordersGrpcId, CommerceAuth.EntitlementCheckPermission, cancellationToken).ConfigureAwait(false);
        await CreateSecondRealmClientRoleAsync(licensingGrpcId, CommerceAuth.LicenseReadPermission, cancellationToken).ConfigureAwait(false);
        await CreateSecondRealmClientRoleAsync(licensingGrpcId, CommerceAuth.LicenseVerifyPermission, cancellationToken).ConfigureAwait(false);

        using var ordersWorkload = await PostSecondRealmAsync(
            "clients",
            ClientDefinition(
                CommerceAuth.OrdersWorkloadClientId,
                publicClient: false,
                directGrants: false,
                audience: CommerceAuth.LicensingGrpcAudience,
                serviceAccounts: true,
                secret: _secondRealmOrdersWorkloadSecret,
                includeOrganization: false),
            cancellationToken).ConfigureAwait(false);
        _ = ordersWorkload;
        using var licensingWorkload = await PostSecondRealmAsync(
            "clients",
            ClientDefinition(
                CommerceAuth.LicensingWorkloadClientId,
                publicClient: false,
                directGrants: false,
                audience: CommerceAuth.OrdersGrpcAudience,
                serviceAccounts: true,
                secret: _secondRealmLicensingWorkloadSecret,
                includeOrganization: false),
            cancellationToken).ConfigureAwait(false);
        _ = licensingWorkload;

        var ordersWorkloadId = await SecondRealmClientIdAsync(CommerceAuth.OrdersWorkloadClientId, cancellationToken).ConfigureAwait(false);
        var licensingWorkloadId = await SecondRealmClientIdAsync(CommerceAuth.LicensingWorkloadClientId, cancellationToken).ConfigureAwait(false);
        var ordersServiceAccount = await SecondRealmServiceAccountUserIdAsync(ordersWorkloadId, cancellationToken).ConfigureAwait(false);
        var licensingServiceAccount = await SecondRealmServiceAccountUserIdAsync(licensingWorkloadId, cancellationToken).ConfigureAwait(false);
        await AssignSecondRealmClientRoleAsync(licensingGrpcId, ordersServiceAccount, CommerceAuth.LicenseReadPermission, cancellationToken).ConfigureAwait(false);
        await AssignSecondRealmClientRoleAsync(licensingGrpcId, ordersServiceAccount, CommerceAuth.LicenseVerifyPermission, cancellationToken).ConfigureAwait(false);
        await AssignSecondRealmClientRoleAsync(ordersGrpcId, licensingServiceAccount, CommerceAuth.EntitlementCheckPermission, cancellationToken).ConfigureAwait(false);
    }

    private async Task<string> CreateSecondRealmUserAsync(string username, CancellationToken cancellationToken)
    {
        using var created = await PostSecondRealmAsync("users", UserDefinition(username), cancellationToken).ConfigureAwait(false);
        _ = created;
        return await SecondRealmUserAsync(username, cancellationToken).ConfigureAwait(false);
    }

    private async Task<string> SecondRealmUserAsync(string username, CancellationToken cancellationToken)
    {
        using var users = await GetSecondRealmAsync("users?username=" + Uri.EscapeDataString(username) + "&exact=true", cancellationToken).ConfigureAwait(false);
        return users.RootElement.EnumerateArray().Single().GetProperty("id").GetString()
            ?? throw new InvalidOperationException("The Keycloak user has no identifier.");
    }

    private async Task CreateSecondRealmClientRoleAsync(string clientId, string name, CancellationToken cancellationToken) =>
        await PostSecondRealmAsync("clients/" + clientId + "/roles", new JsonObject { ["name"] = name }, cancellationToken).ConfigureAwait(false);

    private async Task AssignSecondRealmClientRoleAsync(string resourceClientId, string userId, string role, CancellationToken cancellationToken)
    {
        using var definition = await GetSecondRealmAsync(
            "clients/" + resourceClientId + "/roles/" + Uri.EscapeDataString(role),
            cancellationToken).ConfigureAwait(false);
        using var assigned = await PostSecondRealmAsync(
            "users/" + userId + "/role-mappings/clients/" + resourceClientId,
            new JsonArray(JsonNode.Parse(definition.RootElement.GetRawText())),
            cancellationToken).ConfigureAwait(false);
        _ = assigned;
    }

    private async Task<string> SecondRealmServiceAccountUserIdAsync(string clientId, CancellationToken cancellationToken)
    {
        using var serviceAccount = await GetSecondRealmAsync("clients/" + clientId + "/service-account-user", cancellationToken).ConfigureAwait(false);
        return serviceAccount.RootElement.GetProperty("id").GetString()
            ?? throw new InvalidOperationException("The Keycloak service account has no identifier.");
    }

    private async Task<string> SecondRealmClientIdAsync(string clientId, CancellationToken cancellationToken)
    {
        using var clients = await GetSecondRealmAsync("clients?clientId=" + Uri.EscapeDataString(clientId), cancellationToken).ConfigureAwait(false);
        return clients.RootElement.EnumerateArray().Single().GetProperty("id").GetString()
            ?? throw new InvalidOperationException("The Keycloak client has no identifier.");
    }

    private async Task AuthenticateAdminAsync(CancellationToken cancellationToken)
    {
        using var admin = await GrantAsync(
            new Uri(new Uri(_container.GetBaseAddress()), "realms/master/protocol/openid-connect/token"),
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["grant_type"] = "password",
                ["client_id"] = "admin-cli",
                ["username"] = "admin",
                ["password"] = _adminPassword,
            },
            cancellationToken).ConfigureAwait(false);
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", admin.RootElement.GetProperty("access_token").GetString());
        var lifetimeSeconds = admin.RootElement.TryGetProperty("expires_in", out var expiresIn)
            && expiresIn.TryGetInt32(out var parsedSeconds)
            && parsedSeconds > 0
                ? parsedSeconds
                : 300;
        var marginSeconds = Math.Min(30, Math.Max(1, lifetimeSeconds / 10));
        _adminTokenExpiresAt = DateTimeOffset.UtcNow.AddSeconds(lifetimeSeconds - marginSeconds);
    }

    private Task EnsureAdminTokenAsync(CancellationToken cancellationToken) =>
        _adminTokenExpiresAt != default && DateTimeOffset.UtcNow < _adminTokenExpiresAt
            ? Task.CompletedTask
            : AuthenticateAdminAsync(cancellationToken);

    private async Task CreateRealmRolesAsync(CancellationToken cancellationToken)
    {
        await CreateRealmRoleAsync(CommerceAuth.LicenseReadPermission, cancellationToken).ConfigureAwait(false);
        await CreateRealmRoleAsync(CommerceAuth.LicenseVerifyPermission, cancellationToken).ConfigureAwait(false);
        await CreateRealmRoleAsync(CommerceAuth.EntitlementCheckPermission, cancellationToken).ConfigureAwait(false);
    }

    private async Task<CommerceClientIds> CreateClientsAsync(CancellationToken cancellationToken)
    {
        // Audience-bearing clients exist so the OIDC audience mappers can name them.
        foreach (var audience in new[] { CommerceAuth.OrdersGrpcAudience, CommerceAuth.LicensingGrpcAudience })
        {
            await CreateClientAsync(audience, publicClient: false, directGrants: false, audience: null, cancellationToken).ConfigureAwait(false);
        }

        await CreateClientAsync(CustomerLoginClient, publicClient: true, directGrants: true, audience: CommerceAuth.CommerceCustomerGatewayAudience, cancellationToken).ConfigureAwait(false);
        await CreateClientAsync(AdminLoginClient, publicClient: true, directGrants: true, audience: CommerceAuth.CommerceAdminGatewayAudience, cancellationToken).ConfigureAwait(false);
        await CreateClientAsync(CustomerEdgeClientId, publicClient: false, directGrants: false, audience: null, cancellationToken, serviceAccounts: true, secret: CustomerEdgeClientSecret, organizationScope: true).ConfigureAwait(false);
        await CreateClientAsync(AdminEdgeClientId, publicClient: false, directGrants: false, audience: null, cancellationToken, serviceAccounts: true, secret: AdminEdgeClientSecret).ConfigureAwait(false);
        await CreateClientAsync(OrdersWorkloadClientId, publicClient: false, directGrants: false, audience: null, cancellationToken, serviceAccounts: true, secret: OrdersWorkloadClientSecret).ConfigureAwait(false);
        await CreateClientAsync(LicensingWorkloadClientId, publicClient: false, directGrants: false, audience: null, cancellationToken, serviceAccounts: true, secret: InternalClientSecret).ConfigureAwait(false);
        await CreateClientAsync(WrongClient, publicClient: false, directGrants: false, audience: null, cancellationToken, serviceAccounts: true, secret: WrongClientSecret).ConfigureAwait(false);
        await CreateClientAsync(WrongOrdersClient, publicClient: false, directGrants: false, audience: null, cancellationToken, serviceAccounts: true, secret: _wrongOrdersClientSecret).ConfigureAwait(false);
        await CreateClientAsync(WrongLicensingClient, publicClient: false, directGrants: false, audience: null, cancellationToken, serviceAccounts: true, secret: _wrongLicensingClientSecret).ConfigureAwait(false);

        var customerGatewayId = await ClientIdAsync(CustomerEdgeClientId, cancellationToken).ConfigureAwait(false);
        var adminGatewayId = await ClientIdAsync(AdminEdgeClientId, cancellationToken).ConfigureAwait(false);
        var ordersHttpId = await ClientIdAsync(CommerceAuth.OrdersHttpAudience, cancellationToken).ConfigureAwait(false);
        var ordersGrpcId = await ClientIdAsync(CommerceAuth.OrdersGrpcAudience, cancellationToken).ConfigureAwait(false);
        var licensingGrpcId = await ClientIdAsync(CommerceAuth.LicensingGrpcAudience, cancellationToken).ConfigureAwait(false);
        var ordersWorkloadId = await ClientIdAsync(OrdersWorkloadClientId, cancellationToken).ConfigureAwait(false);
        var licensingWorkloadId = await ClientIdAsync(LicensingWorkloadClientId, cancellationToken).ConfigureAwait(false);
        var wrongId = await ClientIdAsync(WrongClient, cancellationToken).ConfigureAwait(false);
        var wrongOrdersId = await ClientIdAsync(WrongOrdersClient, cancellationToken).ConfigureAwait(false);
        var wrongLicensingId = await ClientIdAsync(WrongLicensingClient, cancellationToken).ConfigureAwait(false);

        // Both public edges delegate exactly one Orders HTTP audience; each private workload has its own.
        await AddAudienceMapperAsync(customerGatewayId, "orders-http-audience", CommerceAuth.OrdersHttpAudience, cancellationToken).ConfigureAwait(false);
        await AddAudienceMapperAsync(adminGatewayId, "orders-http-audience", CommerceAuth.OrdersHttpAudience, cancellationToken).ConfigureAwait(false);
        await AddAudienceMapperAsync(ordersWorkloadId, "licensing-grpc-audience", CommerceAuth.LicensingGrpcAudience, cancellationToken).ConfigureAwait(false);
        await AddAudienceMapperAsync(licensingWorkloadId, "orders-grpc-audience", CommerceAuth.OrdersGrpcAudience, cancellationToken).ConfigureAwait(false);
        await AddAudienceMapperAsync(wrongId, "orders-grpc-audience", CommerceAuth.OrdersGrpcAudience, cancellationToken).ConfigureAwait(false);
        await AddAudienceMapperAsync(wrongId, "licensing-grpc-audience", CommerceAuth.LicensingGrpcAudience, cancellationToken).ConfigureAwait(false);
        await AddAudienceMapperAsync(wrongOrdersId, "orders-grpc-audience", CommerceAuth.OrdersGrpcAudience, cancellationToken).ConfigureAwait(false);
        await AddAudienceMapperAsync(wrongLicensingId, "licensing-grpc-audience", CommerceAuth.LicensingGrpcAudience, cancellationToken).ConfigureAwait(false);

        // Delegated tokens keep the caller's realm roles through the edge clients' role scopes.
        await AddRealmRoleScopeAsync(customerGatewayId, CommerceAuth.CustomerPermission, cancellationToken).ConfigureAwait(false);
        foreach (var role in CommerceRoles)
        {
            await AddRealmRoleScopeAsync(adminGatewayId, role, cancellationToken).ConfigureAwait(false);
        }

        await AssignServiceAccountRealmRoleAsync(ordersWorkloadId, CommerceAuth.LicenseReadPermission, cancellationToken).ConfigureAwait(false);
        await AssignServiceAccountRealmRoleAsync(ordersWorkloadId, CommerceAuth.LicenseVerifyPermission, cancellationToken).ConfigureAwait(false);
        await AssignServiceAccountRealmRoleAsync(licensingWorkloadId, CommerceAuth.EntitlementCheckPermission, cancellationToken).ConfigureAwait(false);

        // A realm client with the right roles and audiences but no commerce allowlist entry.
        await AssignServiceAccountRealmRoleAsync(wrongId, CommerceAuth.EntitlementCheckPermission, cancellationToken).ConfigureAwait(false);
        await AssignServiceAccountRealmRoleAsync(wrongId, CommerceAuth.LicenseReadPermission, cancellationToken).ConfigureAwait(false);
        await AssignServiceAccountRealmRoleAsync(wrongId, CommerceAuth.LicenseVerifyPermission, cancellationToken).ConfigureAwait(false);
        await AssignServiceAccountRealmRoleAsync(wrongId, CommerceAuth.OrdersReadPermission, cancellationToken).ConfigureAwait(false);
        return new CommerceClientIds(
            customerGatewayId,
            adminGatewayId,
            ordersHttpId,
            ordersGrpcId,
            licensingGrpcId,
            ordersWorkloadId,
            licensingWorkloadId,
            wrongId);
    }

    private async Task CreateResourceRolesAsync(CommerceClientIds clients, CancellationToken cancellationToken)
    {
        // Client roles are resource-specific: the gateway checks its own client, Orders and Licensing
        // check the exact audience client that issued the delegated or workload token.
        foreach (var role in CommerceRoles)
        {
            await CreateClientRoleAsync(clients.CustomerGateway, role, cancellationToken).ConfigureAwait(false);
            await CreateClientRoleAsync(clients.AdminGateway, role, cancellationToken).ConfigureAwait(false);
        }

        await CreateClientRoleAsync(clients.CustomerGateway, CommerceAuth.CustomerPermission, cancellationToken).ConfigureAwait(false);
        await CreateClientRoleAsync(clients.OrdersGrpc, CommerceAuth.EntitlementCheckPermission, cancellationToken).ConfigureAwait(false);
        await CreateClientRoleAsync(clients.LicensingGrpc, CommerceAuth.LicenseReadPermission, cancellationToken).ConfigureAwait(false);
        await CreateClientRoleAsync(clients.LicensingGrpc, CommerceAuth.LicenseVerifyPermission, cancellationToken).ConfigureAwait(false);

        await AssignServiceAccountClientRoleAsync(clients.OrdersWorkload, clients.LicensingGrpc, CommerceAuth.LicenseReadPermission, cancellationToken).ConfigureAwait(false);
        await AssignServiceAccountClientRoleAsync(clients.OrdersWorkload, clients.LicensingGrpc, CommerceAuth.LicenseVerifyPermission, cancellationToken).ConfigureAwait(false);
        await AssignServiceAccountClientRoleAsync(clients.LicensingWorkload, clients.OrdersGrpc, CommerceAuth.EntitlementCheckPermission, cancellationToken).ConfigureAwait(false);

        // The unlisted workload also carries the exact resource roles; only its client identity is refused.
        await AssignServiceAccountClientRoleAsync(clients.Wrong, clients.OrdersGrpc, CommerceAuth.EntitlementCheckPermission, cancellationToken).ConfigureAwait(false);
        var wrongOrdersId = await ClientIdAsync(WrongOrdersClient, cancellationToken).ConfigureAwait(false);
        await AssignServiceAccountClientRoleAsync(wrongOrdersId, clients.OrdersGrpc, CommerceAuth.EntitlementCheckPermission, cancellationToken).ConfigureAwait(false);
        await AssignServiceAccountClientRoleAsync(clients.Wrong, clients.LicensingGrpc, CommerceAuth.LicenseReadPermission, cancellationToken).ConfigureAwait(false);
        await AssignServiceAccountClientRoleAsync(clients.Wrong, clients.LicensingGrpc, CommerceAuth.LicenseVerifyPermission, cancellationToken).ConfigureAwait(false);
        var wrongLicensingId = await ClientIdAsync(WrongLicensingClient, cancellationToken).ConfigureAwait(false);
        await AssignServiceAccountClientRoleAsync(wrongLicensingId, clients.LicensingGrpc, CommerceAuth.LicenseReadPermission, cancellationToken).ConfigureAwait(false);
        await AssignServiceAccountClientRoleAsync(wrongLicensingId, clients.LicensingGrpc, CommerceAuth.LicenseVerifyPermission, cancellationToken).ConfigureAwait(false);
        await AssignServiceAccountClientRoleAsync(clients.Wrong, clients.OrdersHttp, CommerceAuth.OrdersReadPermission, cancellationToken).ConfigureAwait(false);
    }

#pragma warning disable MA0051, SA1202 // The fixture tenancy matrix is one ordered provisioning proof.
    private async Task ProvisionTenancyAsync(CommerceClientIds clients, CancellationToken cancellationToken)
    {
        await CreateResourceRolesAsync(clients, cancellationToken).ConfigureAwait(false);
        var tenantOne = await CreateOrganizationAsync(TenantOneAlias, "Commerce tenant one", cancellationToken).ConfigureAwait(false);
        var tenantTwo = await CreateOrganizationAsync(TenantTwoAlias, "Commerce tenant two", cancellationToken).ConfigureAwait(false);
        TenantOneId = tenantOne;
        TenantTwoId = tenantTwo;
        DisabledTenantId = await CreateOrganizationAsync("commerce-tenant-disabled", "Commerce disabled tenant", cancellationToken, enabled: false).ConfigureAwait(false);

        var customerA = await CreateUserAsync("commerce-customer-a", ["commerce.customer"], cancellationToken).ConfigureAwait(false);
        var customerB = await CreateUserAsync("commerce-customer-b", ["commerce.customer"], cancellationToken).ConfigureAwait(false);
        var customerC = await CreateUserAsync("commerce-customer-c", ["commerce.customer"], cancellationToken).ConfigureAwait(false);
        var customerD = await CreateUserAsync("commerce-customer-denied", [], cancellationToken).ConfigureAwait(false);
        var resourceDenied = await CreateUserAsync("commerce-customer-resource-denied", [], cancellationToken).ConfigureAwait(false);
        var staffFull = await CreateUserAsync("commerce-staff-full", CommerceRoles, cancellationToken).ConfigureAwait(false);
        var staffReadOnly = await CreateUserAsync("commerce-staff-read", ["CommerceOrdersRead"], cancellationToken).ConfigureAwait(false);
        var staffDecideOnly = await CreateUserAsync("commerce-staff-decide", ["CommerceOrdersDecide"], cancellationToken).ConfigureAwait(false);
        var staffPlacementOnly = await CreateUserAsync("commerce-staff-placement", ["CommercePlacementRecord"], cancellationToken).ConfigureAwait(false);
        var staffNoRoles = await CreateUserAsync("commerce-staff-no-roles", [], cancellationToken).ConfigureAwait(false);
        var staffWrongResource = await CreateUserAsync("commerce-staff-wrong-resource", [], cancellationToken).ConfigureAwait(false);
        var staffIngressOnly = await CreateUserAsync("commerce-staff-ingress-only", CommerceRoles, cancellationToken).ConfigureAwait(false);

        await AddMemberAsync(tenantOne, customerA, cancellationToken).ConfigureAwait(false);
        await AddMemberAsync(tenantOne, customerB, cancellationToken).ConfigureAwait(false);
        await AddMemberAsync(tenantOne, customerD, cancellationToken).ConfigureAwait(false);
        await AddMemberAsync(tenantOne, resourceDenied, cancellationToken).ConfigureAwait(false);
        await AssignClientRoleAsync(clients.CustomerGateway, resourceDenied, CommerceAuth.CustomerPermission, cancellationToken).ConfigureAwait(false);
        await AssignClientRoleAsync(clients.OrdersHttp, resourceDenied, CommerceAuth.CustomerPermission, cancellationToken).ConfigureAwait(false);
        await AddMemberAsync(tenantTwo, customerC, cancellationToken).ConfigureAwait(false);

        await AssignClientRoleAsync(clients.CustomerGateway, customerA, CommerceAuth.CustomerPermission, cancellationToken).ConfigureAwait(false);
        await AssignClientRoleAsync(clients.OrdersHttp, customerA, CommerceAuth.CustomerPermission, cancellationToken).ConfigureAwait(false);
        await AssignClientRoleAsync(clients.CustomerGateway, customerB, CommerceAuth.CustomerPermission, cancellationToken).ConfigureAwait(false);
        await AssignClientRoleAsync(clients.OrdersHttp, customerB, CommerceAuth.CustomerPermission, cancellationToken).ConfigureAwait(false);
        await AssignClientRoleAsync(clients.CustomerGateway, customerC, CommerceAuth.CustomerPermission, cancellationToken).ConfigureAwait(false);
        await AssignClientRoleAsync(clients.OrdersHttp, customerC, CommerceAuth.CustomerPermission, cancellationToken).ConfigureAwait(false);
        foreach (var role in CommerceRoles)
        {
            await AssignClientRoleAsync(clients.AdminGateway, staffFull, role, cancellationToken).ConfigureAwait(false);
            await AssignClientRoleAsync(clients.OrdersHttp, staffFull, role, cancellationToken).ConfigureAwait(false);
        }

        await AssignClientRoleAsync(clients.AdminGateway, staffReadOnly, CommerceAuth.OrdersReadPermission, cancellationToken).ConfigureAwait(false);
        await AssignClientRoleAsync(clients.OrdersHttp, staffReadOnly, CommerceAuth.OrdersReadPermission, cancellationToken).ConfigureAwait(false);
        await AssignClientRoleAsync(clients.AdminGateway, staffDecideOnly, CommerceAuth.OrdersDecidePermission, cancellationToken).ConfigureAwait(false);
        await AssignClientRoleAsync(clients.OrdersHttp, staffDecideOnly, CommerceAuth.OrdersDecidePermission, cancellationToken).ConfigureAwait(false);
        await AssignClientRoleAsync(clients.AdminGateway, staffPlacementOnly, CommerceAuth.PlacementRecordPermission, cancellationToken).ConfigureAwait(false);
        await AssignClientRoleAsync(clients.OrdersHttp, staffPlacementOnly, CommerceAuth.PlacementRecordPermission, cancellationToken).ConfigureAwait(false);
        foreach (var role in new[] { CommerceAuth.OrdersReadPermission, CommerceAuth.OrdersDecidePermission, CommerceAuth.PlacementRecordPermission })
        {
            await AssignClientRoleAsync(clients.OrdersHttp, staffWrongResource, role, cancellationToken).ConfigureAwait(false);
            await AssignClientRoleAsync(clients.AdminGateway, staffIngressOnly, role, cancellationToken).ConfigureAwait(false);
        }

        CustomerA = new CustomerAccount(TenantOneId, customerA);
        CustomerB = new CustomerAccount(TenantOneId, customerB);
        CustomerC = new CustomerAccount(TenantTwoId, customerC);
        CustomerWithoutCommercePermission = new CustomerAccount(TenantOneId, customerD);
        CustomerResourceDenied = new CustomerAccount(TenantOneId, resourceDenied);
        StaffFull = new StaffAccount(_usernames[staffFull], staffFull);
        StaffReadOnly = new StaffAccount(_usernames[staffReadOnly], staffReadOnly);
        StaffDecideOnly = new StaffAccount(_usernames[staffDecideOnly], staffDecideOnly);
        StaffPlacementOnly = new StaffAccount(_usernames[staffPlacementOnly], staffPlacementOnly);
        StaffNoRoles = new StaffAccount(_usernames[staffNoRoles], staffNoRoles);
        StaffWrongResource = new StaffAccount(_usernames[staffWrongResource], staffWrongResource);
        StaffIngressOnly = new StaffAccount(_usernames[staffIngressOnly], staffIngressOnly);
    }
#pragma warning restore MA0051

    private async Task ImportSharedSigningKeyAsync(Uri componentsUri, SharedSigningKey signingKey, CancellationToken cancellationToken)
    {
        using var imported = await PostAdminAsync(
            componentsUri,
            new JsonObject
            {
                ["name"] = "commerce-fixture-shared-signing",
                ["providerId"] = "rsa",
                ["providerType"] = "org.keycloak.keys.KeyProvider",
                ["config"] = new JsonObject
                {
                    ["priority"] = new JsonArray("200"),
                    ["enabled"] = new JsonArray("true"),
                    ["active"] = new JsonArray("true"),
                    ["algorithm"] = new JsonArray("RS256"),
                    ["publicKey"] = new JsonArray(signingKey.PublicKey),
                    ["privateKey"] = new JsonArray(signingKey.PrivateKey),
                    ["certificate"] = new JsonArray(signingKey.Certificate),
                },
            },
            cancellationToken).ConfigureAwait(false);
        _ = imported;
    }

    private Task<string> LoginAsync(string clientId, string username, string? scope, CancellationToken cancellationToken) =>
        LoginAsync(TokenEndpoint, clientId, username, scope, cancellationToken);

    private async Task<string> LoginAsync(Uri endpoint, string clientId, string username, string? scope, CancellationToken cancellationToken)
    {
        var fields = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["grant_type"] = "password",
            ["client_id"] = clientId,
            ["username"] = username,
            ["password"] = _userPassword,
        };
        if (scope is not null)
        {
            fields["scope"] = scope;
        }

        using var token = await GrantAsync(endpoint, fields, cancellationToken).ConfigureAwait(false);
        return token.RootElement.GetProperty("access_token").GetString()
            ?? throw new InvalidOperationException("The identity provider returned no access token.");
    }

    private async Task<string> ClientCredentialsAsync(
        Uri endpoint,
        string clientId,
        string clientSecret,
        string audience,
        CancellationToken cancellationToken)
    {
        using var token = await GrantAsync(
            endpoint,
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["grant_type"] = "client_credentials",
                ["client_id"] = clientId,
                ["client_secret"] = clientSecret,
                ["audience"] = audience,
            },
            cancellationToken).ConfigureAwait(false);
        return token.RootElement.GetProperty("access_token").GetString()
            ?? throw new InvalidOperationException("The identity provider returned no access token.");
    }

    private async Task<JsonDocument> GrantAsync(Uri endpoint, Dictionary<string, string> fields, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = new FormUrlEncodedContent(fields) };
        using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        _ = response.EnsureSuccessStatusCode();
        var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using var disposeStream = stream.ConfigureAwait(false);
        return await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private async Task CreateRealmRoleAsync(string name, CancellationToken cancellationToken) =>
        await PostAsync("roles", new JsonObject { ["name"] = name }, cancellationToken).ConfigureAwait(false);

    private async Task CreateClientRoleAsync(string clientId, string name, CancellationToken cancellationToken) =>
        await PostAsync("clients/" + clientId + "/roles", new JsonObject { ["name"] = name }, cancellationToken).ConfigureAwait(false);

    private async Task CreateClientAsync(string clientId, bool publicClient, bool directGrants, string? audience, CancellationToken cancellationToken, bool serviceAccounts = false, string? secret = null, bool organizationScope = false)
    {
        var definition = ClientDefinition(clientId, publicClient, directGrants, audience, serviceAccounts, secret, organizationScope);
        using var created = await PostAsync("clients", definition, cancellationToken).ConfigureAwait(false);
        _ = created;
    }

#pragma warning disable SA1204 // The pure client-definition helper stays beside client creation for readability.
    private static JsonObject ClientDefinition(
        string clientId,
        bool publicClient,
        bool directGrants,
        string? audience,
        bool serviceAccounts = false,
        string? secret = null,
        bool organizationScope = false,
        bool includeOrganization = true,
        bool includeAcr = false)
    {
        var defaultScopes = new JsonArray("basic", "profile", "email", "roles");
        if (includeAcr)
        {
            defaultScopes.Add("acr");
        }

        var definition = new JsonObject
        {
            ["clientId"] = clientId,
            ["enabled"] = true,
            ["publicClient"] = publicClient,
            ["standardFlowEnabled"] = false,
            ["directAccessGrantsEnabled"] = directGrants,
            ["serviceAccountsEnabled"] = serviceAccounts,
            ["defaultClientScopes"] = defaultScopes,
        };
        if (includeOrganization && (publicClient || serviceAccounts || organizationScope))
        {
            definition["optionalClientScopes"] = new JsonArray("organization");
            if (organizationScope)
            {
                definition["defaultClientScopes"] = new JsonArray("basic", "profile", "email", "roles", "organization");
            }
        }

        if (secret is not null)
        {
            definition["secret"] = secret;
        }

        if (serviceAccounts)
        {
            definition["attributes"] = new JsonObject
            {
                ["standard.token.exchange.enabled"] = "true",
            };
        }

        if (audience is not null)
        {
            definition["protocolMappers"] = new JsonArray(new JsonObject
            {
                ["name"] = "gateway-audience",
                ["protocol"] = "openid-connect",
                ["protocolMapper"] = "oidc-audience-mapper",
                ["config"] = new JsonObject
                {
                    ["included.client.audience"] = audience,
                    ["access.token.claim"] = "true",
                },
            });
        }

        return definition;
    }
#pragma warning restore SA1204

    private async Task AssignServiceAccountRealmRoleAsync(string clientId, string role, CancellationToken cancellationToken)
    {
        using var serviceAccount = await GetAsync("clients/" + clientId + "/service-account-user", cancellationToken).ConfigureAwait(false);
        var userId = serviceAccount.RootElement.GetProperty("id").GetString();
        using var realmRole = await GetAsync("roles/" + Uri.EscapeDataString(role), cancellationToken).ConfigureAwait(false);
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            AdminUri("users/" + userId + "/role-mappings/realm"))
        {
            Content = new StringContent(new JsonArray(JsonNode.Parse(realmRole.RootElement.GetRawText())).ToJsonString(), Encoding.UTF8, "application/json"),
        };
        using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        _ = response.EnsureSuccessStatusCode();
    }

    private async Task RemoveServiceAccountClientRoleAsync(
        string clientId,
        string resourceClientId,
        string role,
        CancellationToken cancellationToken)
    {
        using var serviceAccount = await GetAsync("clients/" + clientId + "/service-account-user", cancellationToken).ConfigureAwait(false);
        var userId = serviceAccount.RootElement.GetProperty("id").GetString();
        using var definition = await GetAsync("clients/" + resourceClientId + "/roles/" + Uri.EscapeDataString(role), cancellationToken).ConfigureAwait(false);
        using var request = new HttpRequestMessage(
            HttpMethod.Delete,
            AdminUri("users/" + userId + "/role-mappings/clients/" + resourceClientId))
        {
            Content = new StringContent(new JsonArray(JsonNode.Parse(definition.RootElement.GetRawText())).ToJsonString(), Encoding.UTF8, "application/json"),
        };
        using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        _ = response.EnsureSuccessStatusCode();
    }

    private async Task AssignServiceAccountClientRoleAsync(
        string clientId,
        string resourceClientId,
        string role,
        CancellationToken cancellationToken)
    {
        using var serviceAccount = await GetAsync("clients/" + clientId + "/service-account-user", cancellationToken).ConfigureAwait(false);
        var userId = serviceAccount.RootElement.GetProperty("id").GetString();
        using var definition = await GetAsync("clients/" + resourceClientId + "/roles/" + Uri.EscapeDataString(role), cancellationToken).ConfigureAwait(false);
        using var assigned = await PostAsync(
            "users/" + userId + "/role-mappings/clients/" + resourceClientId,
            new JsonArray(JsonNode.Parse(definition.RootElement.GetRawText())),
            cancellationToken).ConfigureAwait(false);
        _ = assigned;
    }

    private async Task AddRealmRoleScopeAsync(string clientId, string role, CancellationToken cancellationToken)
    {
        using var definition = await GetAsync("roles/" + Uri.EscapeDataString(role), cancellationToken).ConfigureAwait(false);
        using var mapping = await PostAsync(
            "clients/" + clientId + "/scope-mappings/realm",
            new JsonArray(JsonNode.Parse(definition.RootElement.GetRawText())),
            cancellationToken).ConfigureAwait(false);
        _ = mapping;
    }

    private async Task AddAudienceMapperAsync(string clientId, string name, string audience, CancellationToken cancellationToken) =>
        await PostAsync(
            "clients/" + clientId + "/protocol-mappers/models",
            new JsonObject
            {
                ["name"] = name,
                ["protocol"] = "openid-connect",
                ["protocolMapper"] = "oidc-audience-mapper",
                ["config"] = new JsonObject
                {
                    ["included.client.audience"] = audience,
                    ["access.token.claim"] = "true",
                },
            },
            cancellationToken).ConfigureAwait(false);

    private async Task<string> ClientIdAsync(string clientId, CancellationToken cancellationToken)
    {
        using var clients = await GetAsync("clients?clientId=" + Uri.EscapeDataString(clientId), cancellationToken).ConfigureAwait(false);
        return clients.RootElement.EnumerateArray().Single().GetProperty("id").GetString()
            ?? throw new InvalidOperationException("The Keycloak client has no identifier.");
    }

    private async Task<Guid> CreateOrganizationAsync(string alias, string name, CancellationToken cancellationToken, bool enabled = true)
    {
        using var created = await PostAsync("organizations", new JsonObject { ["name"] = name, ["alias"] = alias, ["enabled"] = enabled }, cancellationToken).ConfigureAwait(false);
        _ = created;
        using var organizations = await GetAsync("organizations", cancellationToken).ConfigureAwait(false);
        var id = organizations.RootElement.EnumerateArray()
            .Single(item => string.Equals(item.GetProperty("alias").GetString(), alias, StringComparison.Ordinal))
            .GetProperty("id").GetString();
        return Guid.Parse(id!);
    }

    private async Task<string> CreateUserAsync(string username, IReadOnlyList<string> roles, CancellationToken cancellationToken)
    {
        using var created = await PostAsync("users", UserDefinition(username), cancellationToken).ConfigureAwait(false);
        _ = created;
        using var users = await GetAsync("users?username=" + Uri.EscapeDataString(username) + "&exact=true", cancellationToken).ConfigureAwait(false);
        var id = users.RootElement.EnumerateArray().Single().GetProperty("id").GetString()
            ?? throw new InvalidOperationException("The Keycloak user has no identifier.");
        _usernames[id] = username;
        foreach (var role in roles)
        {
            using var realmRole = await GetAsync("roles/" + Uri.EscapeDataString(role), cancellationToken).ConfigureAwait(false);
            using var assigned = await PostAsync("users/" + id + "/role-mappings/realm", new JsonArray(JsonNode.Parse(realmRole.RootElement.GetRawText())), cancellationToken).ConfigureAwait(false);
            _ = assigned;
        }

        return id;
    }

    private JsonObject UserDefinition(string username) => new()
    {
        ["username"] = username,
        ["email"] = username + "@example.test",
        ["firstName"] = "Commerce",
        ["lastName"] = "Fixture",
        ["emailVerified"] = true,
        ["enabled"] = true,
        ["credentials"] = new JsonArray(new JsonObject
        {
            ["type"] = "password",
            ["value"] = _userPassword,
            ["temporary"] = false,
        }),
    };

    private async Task AddMemberAsync(Guid organizationId, string userId, CancellationToken cancellationToken)
    {
        using var member = await PostAsync("organizations/" + organizationId.ToString("D") + "/members", JsonValue.Create(userId), cancellationToken).ConfigureAwait(false);
        _ = member;
    }

    private async Task AssignClientRoleAsync(string clientId, string userId, string role, CancellationToken cancellationToken)
    {
        using var definition = await GetAsync("clients/" + clientId + "/roles/" + Uri.EscapeDataString(role), cancellationToken).ConfigureAwait(false);
        using var assigned = await PostAsync(
            "users/" + userId + "/role-mappings/clients/" + clientId,
            new JsonArray(JsonNode.Parse(definition.RootElement.GetRawText())),
            cancellationToken).ConfigureAwait(false);
        _ = assigned;
    }

    private Task<JsonDocument> PostAsync(string path, JsonNode? body, CancellationToken cancellationToken) =>
        PostAdminAsync(AdminUri(path), body, cancellationToken);

    private Task<JsonDocument> PostSecondRealmAsync(string path, JsonNode? body, CancellationToken cancellationToken) =>
        PostAdminAsync(SecondRealmAdminUri(path), body, cancellationToken);

    private async Task<JsonDocument> GetSecondRealmAsync(string path, CancellationToken cancellationToken)
    {
        await EnsureAdminTokenAsync(cancellationToken).ConfigureAwait(false);
        using var response = await _http.GetAsync(SecondRealmAdminUri(path), cancellationToken).ConfigureAwait(false);
        _ = response.EnsureSuccessStatusCode();
        var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using var disposeStream = stream.ConfigureAwait(false);
        return await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private async Task<JsonDocument> PostAdminAsync(Uri uri, JsonNode? body, CancellationToken cancellationToken)
    {
        await EnsureAdminTokenAsync(cancellationToken).ConfigureAwait(false);
        using var request = new HttpRequestMessage(HttpMethod.Post, uri);
        if (body is not null)
        {
            request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        }

        using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.Conflict)
        {
            return JsonDocument.Parse("null");
        }

        _ = response.EnsureSuccessStatusCode();
        return JsonDocument.Parse(string.IsNullOrEmpty(text) ? "null" : text);
    }

    private async Task<JsonDocument> GetAsync(string path, CancellationToken cancellationToken)
    {
        await EnsureAdminTokenAsync(cancellationToken).ConfigureAwait(false);
        using var response = await _http.GetAsync(AdminUri(path), cancellationToken).ConfigureAwait(false);
        _ = response.EnsureSuccessStatusCode();
        var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using var disposeStream = stream.ConfigureAwait(false);
        return await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private Uri AdminUri(string path) => new(new Uri(_container.GetBaseAddress()), "admin/realms/" + Realm + "/" + path);

    private Uri SecondRealmAdminUri(string path) => new(new Uri(_container.GetBaseAddress()), "admin/realms/" + SecondRealm + "/" + path);

    internal sealed record SharedSigningKey(string PublicKey, string PrivateKey, string Certificate);

    private sealed record CommerceClientIds(
        string CustomerGateway,
        string AdminGateway,
        string OrdersHttp,
        string OrdersGrpc,
        string LicensingGrpc,
        string OrdersWorkload,
        string LicensingWorkload,
        string Wrong);
}
