using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Networks;
using Npgsql;
using Testcontainers.PostgreSql;
using TestSupport;
using Xunit;

namespace Commerce.TestSupport;

/// <summary>Disposable service databases, shared placement target and a physical streaming standby.</summary>
public sealed class CommercePostgresFixture : IAsyncLifetime
{
    private const string User = "placement";
    private const string ReloadConfigSql = "SELECT pg_reload_conf();";
    private const string PlacementBindingUpsertSql =
        "INSERT INTO teck_commerce.placement_binding (tenant_id, order_id, subscription_id, placement_id)\n" +
        "VALUES ($1, $2, $3, $4)\n" +
        "ON CONFLICT (tenant_id, order_id, subscription_id) DO UPDATE SET placement_id = EXCLUDED.placement_id;";

    private const string StandbyBindingSql =
        "SELECT pg_is_in_recovery(), EXISTS (\n" +
        "    SELECT 1 FROM teck_commerce.placement_binding\n" +
        "    WHERE tenant_id = $1 AND order_id = $2 AND subscription_id = $3 AND placement_id = $4);";

    private const string SetRoleSettingsSql =
        "SELECT set_config('commerce.fixture_new_role', $1, true), " +
        "set_config('commerce.fixture_new_role_password', $2, true);";

    private const string CreateLoginRoleSql =
        "DO $do$ BEGIN EXECUTE format('CREATE ROLE %I WITH LOGIN PASSWORD %L', " +
        "current_setting('commerce.fixture_new_role'), " +
        "current_setting('commerce.fixture_new_role_password')); END $do$;";

    private const string CreateReplicationRoleSql =
        "DO $do$ BEGIN EXECUTE format('CREATE ROLE %I WITH REPLICATION LOGIN PASSWORD %L', " +
        "current_setting('commerce.fixture_new_role'), " +
        "current_setting('commerce.fixture_new_role_password')); END $do$;";

    private const string SharedTargetSetupSql =
        "CREATE SCHEMA teck_commerce;\n" +
        "CREATE TABLE teck_commerce.placement_binding (\n" +
        "    tenant_id uuid NOT NULL,\n" +
        "    order_id uuid NOT NULL,\n" +
        "    subscription_id uuid NOT NULL,\n" +
        "    placement_id text NOT NULL,\n" +
        "    PRIMARY KEY (tenant_id, order_id, subscription_id));\n" +
        "CREATE SCHEMA tenant_one;\n" +
        "CREATE SCHEMA tenant_two;\n" +
        "CREATE TABLE tenant_one.fixture_row (value text NOT NULL);\n" +
        "CREATE TABLE tenant_two.fixture_row (value text NOT NULL);\n" +
        "INSERT INTO tenant_one.fixture_row VALUES ('tenant-one-row');\n" +
        "INSERT INTO tenant_two.fixture_row VALUES ('tenant-two-row');\n" +
        "GRANT USAGE ON SCHEMA tenant_one TO fixture_tenant_one;\n" +
        "GRANT SELECT ON tenant_one.fixture_row TO fixture_tenant_one;\n" +
        "GRANT USAGE ON SCHEMA tenant_two TO fixture_tenant_two;\n" +
        "GRANT SELECT ON tenant_two.fixture_row TO fixture_tenant_two;\n" +
        "GRANT USAGE ON SCHEMA teck_commerce TO commerce_marker_reader;\n" +
        "GRANT SELECT ON teck_commerce.placement_binding TO commerce_marker_reader;";

    private const string DedicatedTargetSetupSql =
        "CREATE SCHEMA teck_commerce;\n" +
        "CREATE TABLE teck_commerce.placement_binding (\n" +
        "    tenant_id uuid NOT NULL,\n" +
        "    order_id uuid NOT NULL,\n" +
        "    subscription_id uuid NOT NULL,\n" +
        "    placement_id text NOT NULL,\n" +
        "    PRIMARY KEY (tenant_id, order_id, subscription_id));\n" +
        "GRANT USAGE ON SCHEMA teck_commerce TO commerce_marker_reader;\n" +
        "GRANT SELECT ON teck_commerce.placement_binding TO commerce_marker_reader;";

    private static readonly string StartScript = string.Join(
        '\n',
        "set -e",
        "cp /tmp/commerce-tls/server.crt /var/lib/postgresql/server.crt",
        "cp /tmp/commerce-tls/server.key /var/lib/postgresql/server.key",
        "chmod 600 /var/lib/postgresql/server.key",
        "exec /usr/local/bin/docker-entrypoint.sh \\",
        "  -c ssl=on \\",
        "  -c ssl_cert_file=/var/lib/postgresql/server.crt \\",
        "  -c ssl_key_file=/var/lib/postgresql/server.key");

    private static readonly string[] EnableReplicationHostRule =
        [
            "bash",
            "-c",
            "echo 'host replication replicator 0.0.0.0/0 scram-sha-256' >> \"$PGDATA/pg_hba.conf\"",
        ];

    private readonly string _password = RandomNumberGenerator.GetHexString(48);
    private readonly string _replicationPassword = RandomNumberGenerator.GetHexString(48);
    private readonly string _ordersUserPassword = RandomNumberGenerator.GetHexString(48);
    private readonly string _tenantOnePassword = RandomNumberGenerator.GetHexString(48);
    private readonly string _tenantTwoPassword = RandomNumberGenerator.GetHexString(48);
    private readonly string _tlsDirectory = Path.Combine(Path.GetTempPath(), "commerce-tls-" + RandomNumberGenerator.GetHexString(12));
    private readonly INetwork _network = new NetworkBuilder().Build();
    private readonly bool _provisionDedicatedStandby;
    private readonly bool _ordersOnly;
    private readonly PostgresTestDatabase? _ordersCopy;
    private readonly PostgresTestDatabase? _sharedCopy;
    private readonly PostgresTestDatabase? _dedicatedCopy;
    private PostgreSqlContainer _orders = null!;
    private PostgreSqlContainer _licensing = null!;
    private PostgreSqlContainer _shared = null!;
    private PostgreSqlContainer _dedicated = null!;
    private PostgreSqlContainer? _standby;
    private PostgreSqlContainer? _ordersStandby;
    private PostgresEndpoint? _dedicatedStandby;

    /// <summary>Initializes a new instance of the <see cref="CommercePostgresFixture"/> class with both placement targets and their dedicated standby.</summary>
    public CommercePostgresFixture()
        : this(provisionDedicatedStandby: true)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="CommercePostgresFixture"/> class, optionally omitting the dedicated placement standby.</summary>
    /// <param name="provisionDedicatedStandby">Whether to provision the dedicated placement physical standby.</param>
    /// <param name="ordersOnly">Omit the Licensing primary when Licensing is a test double.</param>
    internal CommercePostgresFixture(bool provisionDedicatedStandby, bool ordersOnly = false)
    {
        _provisionDedicatedStandby = provisionDedicatedStandby;
        _ordersOnly = ordersOnly;
    }

    /// <summary>Initializes a new instance of the <see cref="CommercePostgresFixture"/> class with private databases on the template servers.</summary>
    /// <param name="template">Owns the servers, logins and TLS files.</param>
    internal CommercePostgresFixture(CommercePostgresFixture template)
    {
        _ordersOnly = true;
        _password = template._password;
        _ordersUserPassword = template._ordersUserPassword;
        _tenantOnePassword = template._tenantOnePassword;
        _tenantTwoPassword = template._tenantTwoPassword;
        _ordersCopy = new PostgresTestDatabase(template.Orders.ConnectionString);
        _sharedCopy = new PostgresTestDatabase(template.SharedTarget.ConnectionString);
        _dedicatedCopy = new PostgresTestDatabase(template.DedicatedTarget.ConnectionString);
        Orders = CopyEndpoint(template.Orders, _ordersCopy);
        SharedTarget = CopyEndpoint(template.SharedTarget, _sharedCopy);
        DedicatedTarget = CopyEndpoint(template.DedicatedTarget, _dedicatedCopy);
    }

    /// <summary>Gets the Orders service database endpoint.</summary>
    public PostgresEndpoint Orders { get; private set; } = null!;

    /// <summary>Gets the Licensing service database endpoint.</summary>
    public PostgresEndpoint Licensing { get; private set; } = null!;

    /// <summary>Gets the shared precreated placement target.</summary>
    public PostgresEndpoint SharedTarget { get; private set; } = null!;

    /// <summary>Gets the dedicated precreated tenant placement target.</summary>
    public PostgresEndpoint DedicatedTarget { get; private set; } = null!;

    /// <summary>Gets the physical read-only standby of the dedicated target.</summary>
    /// <exception cref="InvalidOperationException">The fixture was created without the dedicated placement standby.</exception>
    public PostgresEndpoint DedicatedStandby =>
        _dedicatedStandby
        ?? throw new InvalidOperationException("The dedicated placement standby was not provisioned for this fixture.");

    /// <summary>Gets the shared-target read-only marker connection.</summary>
    public string SharedMarkerConnection => Connection(SharedTarget, "commerce_marker_reader", _password);

    /// <summary>Gets the dedicated primary read-only marker connection.</summary>
    public string DedicatedMarkerConnection => Connection(DedicatedTarget, "commerce_marker_reader", _password);

    /// <summary>Gets the dedicated standby read-only marker connection.</summary>
    public string DedicatedStandbyMarkerConnection => Connection(DedicatedStandby, "commerce_marker_reader", _password);

    /// <summary>Gets the tenant-one fixture role connection string for the shared target.</summary>
    public string TenantOneReadConnection => Connection(SharedTarget, "fixture_tenant_one", _tenantOnePassword);

    /// <summary>Gets the tenant-two fixture role connection string for the shared target.</summary>
    public string TenantTwoReadConnection => Connection(SharedTarget, "fixture_tenant_two", _tenantTwoPassword);

    /// <summary>Gets the restricted Orders runtime login created before Orders migrations.</summary>
    internal string OrdersRuntimeConnection => Connection(Orders, "orders_user", _ordersUserPassword);

    /// <summary>Gets a value indicating whether the dedicated placement standby is provisioned.</summary>
    internal bool HasDedicatedStandby => _dedicatedStandby is not null;

    internal IReadOnlyList<string> ContainerIds
    {
        get
        {
            if (_ordersCopy is not null)
            {
                return [];
            }

            var ids = new List<string> { _orders.Id, _shared.Id, _dedicated.Id };
            if (!_ordersOnly)
            {
                ids.Add(_licensing.Id);
            }

            if (_standby is not null)
            {
                ids.Add(_standby.Id);
            }

            if (_ordersStandby is not null)
            {
                ids.Add(_ordersStandby.Id);
            }

            return ids;
        }
    }

    /// <summary>Inserts the manual-operator placement binding on a precreated target.</summary>
    /// <param name="target">The placement target endpoint.</param>
    /// <param name="binding">Authoritative tenant/order/subscription/placement binding.</param>
    /// <param name="cancellationToken">Operation cancellation.</param>
    /// <returns>The insert task.</returns>
    public static async Task BindPlacementAsync(PostgresEndpoint target, PlacementBinding binding, CancellationToken cancellationToken)
    {
        var connection = new NpgsqlConnection(target.AdminConnectionString);
        await using var connectionLifetime = connection.ConfigureAwait(false);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        var command = connection.CreateCommand();
        await using var commandLifetime = command.ConfigureAwait(false);
        command.CommandText = PlacementBindingUpsertSql;
        _ = command.Parameters.AddWithValue(binding.TenantId);
        _ = command.Parameters.AddWithValue(binding.OrderId);
        _ = command.Parameters.AddWithValue(binding.SubscriptionId);
        _ = command.Parameters.AddWithValue(binding.PlacementId.ToString("D"));
        _ = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async ValueTask InitializeAsync()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(6));
        if (_ordersCopy is not null && _sharedCopy is not null && _dedicatedCopy is not null)
        {
            await Task.WhenAll(_ordersCopy.CreateAsync(deadline.Token), _sharedCopy.CreateAsync(deadline.Token), _dedicatedCopy.CreateAsync(deadline.Token)).ConfigureAwait(false);
            return;
        }

        CreateTlsFiles();
        await _network.CreateAsync(deadline.Token).ConfigureAwait(false);
        _orders = CreateContainer("commerce-orders-db", "orders");
        if (!_ordersOnly)
        {
            _licensing = CreateContainer("commerce-licensing-db", "licensing");
        }

        _shared = CreateContainer("commerce-shared-target", "commerce_fixture");
        _dedicated = CreateContainer("commerce-dedicated-target", "dedicated_tenant");
        await Task.WhenAll(
            _orders.StartAsync(deadline.Token),
            _ordersOnly ? Task.CompletedTask : _licensing.StartAsync(deadline.Token),
            _shared.StartAsync(deadline.Token),
            _dedicated.StartAsync(deadline.Token)).ConfigureAwait(false);
        Orders = Endpoint(_orders, "orders");
        await CreateOrdersRuntimeRoleAsync(deadline.Token).ConfigureAwait(false);
        if (!_ordersOnly)
        {
            Licensing = Endpoint(_licensing, "licensing");
        }

        SharedTarget = Endpoint(_shared, "commerce_fixture");
        DedicatedTarget = Endpoint(_dedicated, "dedicated_tenant");

        await InitializeSharedAsync(deadline.Token).ConfigureAwait(false);
        await InitializeDedicatedAsync(deadline.Token).ConfigureAwait(false);
        if (_provisionDedicatedStandby)
        {
            await EnableReplicationAsync(_dedicated, DedicatedTarget, deadline.Token).ConfigureAwait(false);
            _standby = CreateStandby("commerce-dedicated-standby", DedicatedTarget.Database, "commerce-dedicated-target");
            await _standby.StartAsync(deadline.Token).ConfigureAwait(false);
            _dedicatedStandby = Endpoint(_standby, "dedicated_tenant");
        }
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        if (_ordersCopy is not null && _sharedCopy is not null && _dedicatedCopy is not null)
        {
            Db.Release(_ordersCopy.ConnectionString);
            Db.Release(_sharedCopy.ConnectionString);
            Db.Release(_dedicatedCopy.ConnectionString);
            await CommerceFixtureCleanup.DisposeAsync(_ordersCopy, _sharedCopy, _dedicatedCopy).ConfigureAwait(false);
            return;
        }

        try
        {
            await CommerceFixtureCleanup.DisposeAsync(_ordersStandby, _standby, _dedicated, _shared, _licensing, _orders, _network).ConfigureAwait(false);
        }
        finally
        {
            if (Directory.Exists(_tlsDirectory))
            {
                Directory.Delete(_tlsDirectory, recursive: true);
            }
        }
    }

    /// <summary>Waits for a physical standby to replay a placement binding.</summary>
    /// <param name="binding">The expected binding.</param>
    /// <param name="cancellationToken">Operation cancellation.</param>
    /// <returns>The bounded wait task.</returns>
    /// <exception cref="InvalidOperationException">The fixture was created without the dedicated placement standby.</exception>
    public async Task WaitForStandbyBindingAsync(PlacementBinding binding, CancellationToken cancellationToken)
    {
        if (_standby is null)
        {
            throw new InvalidOperationException("The dedicated placement standby was not provisioned for this fixture.");
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(60));
        while (true)
        {
            var connection = new NpgsqlConnection(DedicatedStandby.AdminConnectionString);
            await using var connectionLifetime = connection.ConfigureAwait(false);
            await connection.OpenAsync(deadline.Token).ConfigureAwait(false);
            var command = connection.CreateCommand();
            await using var commandLifetime = command.ConfigureAwait(false);
            command.CommandText = StandbyBindingSql;
            _ = command.Parameters.AddWithValue(binding.TenantId);
            _ = command.Parameters.AddWithValue(binding.OrderId);
            _ = command.Parameters.AddWithValue(binding.SubscriptionId);
            _ = command.Parameters.AddWithValue(binding.PlacementId.ToString("D"));
            var reader = await command.ExecuteReaderAsync(deadline.Token).ConfigureAwait(false);
            await using var readerLifetime = reader.ConfigureAwait(false);
            if (await reader.ReadAsync(deadline.Token).ConfigureAwait(false)
                && reader.GetBoolean(0)
                && reader.GetBoolean(1))
            {
                return;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(250), deadline.Token).ConfigureAwait(false);
        }
    }

    /// <summary>Starts a service standby after the owning migration has created the Orders schema on the primary.</summary>
    /// <param name="cancellationToken">Provisioning cancellation.</param>
    /// <returns>The standby and the same read-only login on the primary.</returns>
    /// <exception cref="InvalidOperationException">The fixture already provisioned an Orders service standby.</exception>
    internal async Task<(PostgresEndpoint Standby, string PrimaryReader)> StartOrdersStandbyAsync(CancellationToken cancellationToken)
    {
        if (_ordersStandby is not null)
        {
            throw new InvalidOperationException("The Orders service standby was already provisioned for this fixture.");
        }

        const string reader = "orders_fixture_reader";
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        var password = RandomNumberGenerator.GetHexString(48);
        var admin = new NpgsqlConnection(Orders.AdminConnectionString);
        await using (admin.ConfigureAwait(false))
        {
            await admin.OpenAsync(deadline.Token).ConfigureAwait(false);
            await CreateLoginRoleAsync(admin, reader, password, deadline.Token).ConfigureAwait(false);
            var grants = admin.CreateCommand();
            await using var lifetime = grants.ConfigureAwait(false);
            grants.CommandText = "GRANT USAGE ON SCHEMA orders TO orders_fixture_reader; " +
                "GRANT SELECT ON ALL TABLES IN SCHEMA orders TO orders_fixture_reader;";
            _ = await grants.ExecuteNonQueryAsync(deadline.Token).ConfigureAwait(false);
        }

        await EnableReplicationAsync(_orders, Orders, deadline.Token).ConfigureAwait(false);
        _ordersStandby = CreateStandby("commerce-orders-standby", Orders.Database, "commerce-orders-db");
        await _ordersStandby.StartAsync(deadline.Token).ConfigureAwait(false);
        var standby = Endpoint(_ordersStandby, Orders.Database);
        return (standby with { ConnectionString = Connection(standby, reader, password) }, Connection(Orders, reader, password));
    }

    private static PostgresEndpoint CopyEndpoint(PostgresEndpoint source, PostgresTestDatabase copy) =>
        source with { Database = copy.Name, ConnectionString = copy.ConnectionString, AdminConnectionString = copy.ConnectionString };

    private static string Connection(PostgresEndpoint endpoint, string user, string password) =>
        new NpgsqlConnectionStringBuilder(endpoint.ConnectionString)
        {
            Username = user,
            Password = password,
        }.ConnectionString;

    private static async Task CreateLoginRoleAsync(
        NpgsqlConnection connection,
        string role,
        string password,
        CancellationToken cancellationToken)
    {
        var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using var transactionLifetime = transaction.ConfigureAwait(false);
        await SetRoleSettingsAsync(connection, transaction, role, password, cancellationToken).ConfigureAwait(false);
        var command = connection.CreateCommand();
        await using var commandLifetime = command.ConfigureAwait(false);
        command.Transaction = transaction;
        command.CommandText = CreateLoginRoleSql;
        _ = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task CreateReplicationRoleAsync(
        NpgsqlConnection connection,
        string role,
        string password,
        CancellationToken cancellationToken)
    {
        var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using var transactionLifetime = transaction.ConfigureAwait(false);
        await SetRoleSettingsAsync(connection, transaction, role, password, cancellationToken).ConfigureAwait(false);
        var command = connection.CreateCommand();
        await using var commandLifetime = command.ConfigureAwait(false);
        command.Transaction = transaction;
        command.CommandText = CreateReplicationRoleSql;
        _ = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task SetRoleSettingsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string role,
        string password,
        CancellationToken cancellationToken)
    {
        var command = connection.CreateCommand();
        await using var commandLifetime = command.ConfigureAwait(false);
        command.Transaction = transaction;
        command.CommandText = SetRoleSettingsSql;
        _ = command.Parameters.AddWithValue(role);
        _ = command.Parameters.AddWithValue(password);
        _ = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task EnableReplicationAsync(PostgreSqlContainer primary, PostgresEndpoint endpoint, CancellationToken cancellationToken)
    {
        var admin = new NpgsqlConnection(endpoint.AdminConnectionString);
        await using var lifetime = admin.ConfigureAwait(false);
        await admin.OpenAsync(cancellationToken).ConfigureAwait(false);
        await CreateReplicationRoleAsync(admin, "replicator", _replicationPassword, cancellationToken).ConfigureAwait(false);
        var hba = await primary.ExecAsync(EnableReplicationHostRule, cancellationToken).ConfigureAwait(false);
        if (hba.ExitCode != 0)
        {
            throw new InvalidOperationException("The fixture could not enable the replication host rule: " + hba.Stderr);
        }

        var reload = admin.CreateCommand();
        await using var reloadLifetime = reload.ConfigureAwait(false);
        reload.CommandText = ReloadConfigSql;
        _ = await reload.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private PostgreSqlContainer CreateContainer(string name, string database, string? script = null) =>
        new PostgreSqlBuilder("dhi.io/postgres:18.7-alpine@sha256:8bffc47fc01fbad9a7346bb6ec483363bbf1731bf21e2981e4f18630a10bac75")
            .WithNetwork(_network)
            .WithNetworkAliases(name)
            .WithDatabase(database)
            .WithUsername(User)
            .WithPassword(_password)
            .WithResourceMapping(DirectoryPath.Of(_tlsDirectory), DirectoryPath.Of("/tmp/commerce-tls"))
            .WithEntrypoint("bash")
            .WithCommand(new OverwriteEnumerable<string>(["-c", script ?? StartScript]))

            // A standby's outbound pg_basebackup socket also matches a generic port-5432 check.
            .WithWaitStrategy(script is null
                ? Wait.ForUnixContainer().UntilInternalTcpPortIsAvailable(5432)
                : Wait.ForUnixContainer().UntilCommandIsCompleted("pg_isready", "-h", "127.0.0.1", "-d", database, "-U", User))
            .Build();

    private PostgreSqlContainer CreateStandby(string name, string database, string primary) =>
        CreateContainer(name, database, string.Join(
            '\n',
            "set -e",
            $"until pg_isready -h {primary} -p 5432 -U replicator; do sleep 1; done",
            $"PGPASSWORD={_replicationPassword} pg_basebackup -h {primary} -p 5432 -U replicator -D \"$PGDATA\" -Fp -Xs -R",
            StartScript));

    private async Task InitializeSharedAsync(CancellationToken cancellationToken)
    {
        var connection = new NpgsqlConnection(SharedTarget.AdminConnectionString);
        await using var connectionLifetime = connection.ConfigureAwait(false);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await CreateLoginRoleAsync(connection, "fixture_tenant_one", _tenantOnePassword, cancellationToken).ConfigureAwait(false);
        await CreateLoginRoleAsync(connection, "fixture_tenant_two", _tenantTwoPassword, cancellationToken).ConfigureAwait(false);
        await CreateLoginRoleAsync(connection, "commerce_marker_reader", _password, cancellationToken).ConfigureAwait(false);

        var command = connection.CreateCommand();
        await using var commandLifetime = command.ConfigureAwait(false);
        command.CommandText = SharedTargetSetupSql;
        _ = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task InitializeDedicatedAsync(CancellationToken cancellationToken)
    {
        var connection = new NpgsqlConnection(DedicatedTarget.AdminConnectionString);
        await using var connectionLifetime = connection.ConfigureAwait(false);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await CreateLoginRoleAsync(connection, "commerce_marker_reader", _password, cancellationToken).ConfigureAwait(false);

        var command = connection.CreateCommand();
        await using var commandLifetime = command.ConfigureAwait(false);
        command.CommandText = DedicatedTargetSetupSql;
        _ = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private PostgresEndpoint Endpoint(PostgreSqlContainer container, string database)
    {
        var host = container.Hostname;
        var port = container.GetMappedPublicPort(5432);
        var builder = new NpgsqlConnectionStringBuilder
        {
            Host = host,
            Port = port,
            Database = database,
            Username = User,
            Password = _password,
            SslMode = SslMode.VerifyFull,
            RootCertificate = Path.Combine(_tlsDirectory, "server.crt"),
            Timeout = 10,
            CommandTimeout = 10,
        };
        var admin = new NpgsqlConnectionStringBuilder(builder.ConnectionString)
        {
            Username = User,
            Password = _password,
        };
        return new PostgresEndpoint(builder.ConnectionString, admin.ConnectionString, host, port, database);
    }

    private async Task CreateOrdersRuntimeRoleAsync(CancellationToken cancellationToken)
    {
        var connection = new NpgsqlConnection(Orders.AdminConnectionString);
        await using var connectionLifetime = connection.ConfigureAwait(false);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await CreateLoginRoleAsync(connection, "orders_user", _ordersUserPassword, cancellationToken).ConfigureAwait(false);
    }

    private void CreateTlsFiles()
    {
        Directory.CreateDirectory(_tlsDirectory);
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=commerce-fixture", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(
            certificateAuthority: false,
            hasPathLengthConstraint: false,
            pathLengthConstraint: 0,
            critical: false));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment,
            critical: false));
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("localhost");
        names.AddDnsName("commerce-dedicated-target");
        names.AddDnsName("commerce-dedicated-standby");
        names.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
        File.WriteAllText(Path.Combine(_tlsDirectory, "server.crt"), certificate.ExportCertificatePem());
        File.WriteAllText(Path.Combine(_tlsDirectory, "server.key"), rsa.ExportPkcs8PrivateKeyPem());
    }
}
