using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text.Json;
using Npgsql;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;

namespace Teck.Cloud.AppHost.Commerce;

internal static class Provisioning
{
    private const string CreateRole = "DO $do$ BEGIN EXECUTE format('CREATE ROLE %I LOGIN PASSWORD %L'," +
        "current_setting('fixture.login'), current_setting('fixture.pass')); END $do$;";

    private const string FixtureActor = "commerce-aspire-fixture";

    private const string FixtureReason = "synthetic disposable Aspire staff grant";

    private const string OrdersGrants =
        "CREATE SCHEMA orders; CREATE SCHEMA orders_messaging; " +
        "GRANT USAGE ON SCHEMA orders, orders_messaging TO orders_user; " +
        "ALTER DEFAULT PRIVILEGES IN SCHEMA orders, orders_messaging GRANT SELECT, INSERT, UPDATE, DELETE ON TABLES TO orders_user; " +
        "ALTER DEFAULT PRIVILEGES IN SCHEMA orders, orders_messaging GRANT USAGE, SELECT ON SEQUENCES TO orders_user;";

    private const string LicensingGrants =
        "CREATE SCHEMA licensing; CREATE SCHEMA licensing_messages; " +
        "GRANT USAGE ON SCHEMA licensing, licensing_messages TO licensing_user; " +
        "ALTER DEFAULT PRIVILEGES IN SCHEMA licensing, licensing_messages GRANT SELECT, INSERT, UPDATE, DELETE ON TABLES TO licensing_user; " +
        "ALTER DEFAULT PRIVILEGES IN SCHEMA licensing, licensing_messages GRANT USAGE, SELECT ON SEQUENCES TO licensing_user;";

    internal static async Task ProvisionDatabasesAsync(RunSettings run, CancellationToken token)
    {
        var connection = new NpgsqlConnection(run.Database("postgres"));
        await using var lifetime = connection.ConfigureAwait(false);
        await connection.OpenAsync(token).ConfigureAwait(false);
        foreach (var name in new[] { "storefront_auth", "admin_auth", "orders_user", "orders_migrator", "licensing_user", "licensing_migrator" })
        {
            var settings = new NpgsqlCommand("SELECT set_config('fixture.login', $1, false), set_config('fixture.pass', $2, false)", connection);
            await using var settingsLifetime = settings.ConfigureAwait(false);
            _ = settings.Parameters.AddWithValue(name);
            _ = settings.Parameters.AddWithValue(run.Secret(name));
            _ = await settings.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            var role = new NpgsqlCommand(CreateRole, connection);
            await using var roleLifetime = role.ConfigureAwait(false);
            _ = await role.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }

        var create = new NpgsqlBatch(connection)
        {
            BatchCommands =
            {
                new NpgsqlBatchCommand("CREATE DATABASE orders OWNER orders_migrator"),
                new NpgsqlBatchCommand("CREATE DATABASE licensing OWNER licensing_migrator"),
                new NpgsqlBatchCommand("CREATE DATABASE storefront_auth OWNER storefront_auth"),
                new NpgsqlBatchCommand("CREATE DATABASE admin_auth OWNER admin_auth"),
                new NpgsqlBatchCommand("REVOKE ALL ON DATABASE orders, licensing, keycloak, storefront_auth, admin_auth, postgres, template1 FROM PUBLIC"),
                new NpgsqlBatchCommand("GRANT CONNECT ON DATABASE orders TO orders_user"),
                new NpgsqlBatchCommand("GRANT CONNECT ON DATABASE licensing TO licensing_user"),
                new NpgsqlBatchCommand("GRANT CONNECT ON DATABASE storefront_auth TO storefront_auth"),
                new NpgsqlBatchCommand("GRANT CONNECT ON DATABASE admin_auth TO admin_auth"),
            },
            EnableErrorBarriers = true,
        };
        await using var createLifetime = create.ConfigureAwait(false);
        _ = await create.ExecuteNonQueryAsync(token).ConfigureAwait(false);

        // Default grants cover future EF and Wolverine objects, excluding the public EF history table.
        foreach (var service in new[] { "orders", "licensing" })
        {
            var owner = new NpgsqlConnection(run.ServiceDatabase(service, migrate: true));
            await using var ownerLifetime = owner.ConfigureAwait(false);
            await owner.OpenAsync(token).ConfigureAwait(false);
            var grant = string.Equals(service, "orders", StringComparison.Ordinal)
                ? new NpgsqlCommand(OrdersGrants, owner)
                : new NpgsqlCommand(LicensingGrants, owner);
            await using var grantLifetime = grant.ConfigureAwait(false);
            _ = await grant.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }
    }

    internal static async Task InitializeAsync(RunSettings run, Func<RunSettings, CancellationToken, Task> migrate, CancellationToken token)
    {
        await ProvisionDatabasesAsync(run, token).ConfigureAwait(false);
        foreach (var target in new[] { "shared", "dedicated", "standby" })
        {
            var standby = string.Equals(target, "standby", StringComparison.Ordinal);
            await WaitForPlacementAsync(run.Database("placement", target, reader: true), standby, token).ConfigureAwait(false);
        }

        await migrate(run, token).ConfigureAwait(false);
        await SeedStaffGrantsAsync(run, token).ConfigureAwait(false);
        await DeclareAsync(run, token).ConfigureAwait(false);
    }

    internal static async Task<bool> TryBindAsync(RunSettings run, string tier, Payment payment, CancellationToken token)
    {
        const string approved = """SELECT "SubscriptionId" FROM orders."Orders" WHERE "Id" = $1 AND "TenantId" = $2 AND "PaymentStatus" = 2 AND "ApprovalStatus" = 2 AND "CheckoutProviderSessionId" = $3""";
        var orders = new NpgsqlConnection(run.ServiceDatabase("orders"));
        await using var lifetime = orders.ConfigureAwait(false);
        await orders.OpenAsync(token).ConfigureAwait(false);
        var query = new NpgsqlCommand(approved, orders);
        await using var queryLifetime = query.ConfigureAwait(false);
        _ = query.Parameters.AddWithValue(payment.OrderId);
        _ = query.Parameters.AddWithValue(run.Tenants[tier].ToString("D"));
        _ = query.Parameters.AddWithValue(payment.SessionId);
        if (await query.ExecuteScalarAsync(token).ConfigureAwait(false) is not Guid subscription || subscription != payment.SubscriptionId)
        {
            return false;
        }

        await BindPlacementAsync(run, tier, payment.TenantId, payment.OrderId, subscription, token).ConfigureAwait(false);
        return true;
    }

    /// <summary>Bind only sandbox orders that Orders has marked paid and approved for a seeded tenant.</summary>
    /// <param name="run">The current Commerce stack.</param>
    /// <param name="token">Dashboard command cancellation.</param>
    internal static async Task<int> BindApprovedSandboxAsync(RunSettings run, CancellationToken token)
    {
        const string sql = """SELECT "Id", "SubscriptionId" FROM orders."Orders" WHERE "TenantId" = $1 AND "PaymentStatus" = 2 AND "ApprovalStatus" = 2 AND "CheckoutProviderSessionId" IS NOT NULL AND "SubscriptionId" IS NOT NULL""";
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(45));
        var orders = new NpgsqlConnection(run.ServiceDatabase("orders"));
        await using var lifetime = orders.ConfigureAwait(false);
        await orders.OpenAsync(limit.Token).ConfigureAwait(false);
        var count = 0;
        foreach (var (tier, tenant) in run.Tenants)
        {
            var query = new NpgsqlCommand(sql, orders);
            await using var queryLifetime = query.ConfigureAwait(false);
            _ = query.Parameters.AddWithValue(tenant.ToString("D"));
            var reader = await query.ExecuteReaderAsync(limit.Token).ConfigureAwait(false);
            await using var readerLifetime = reader.ConfigureAwait(false);
            while (await reader.ReadAsync(limit.Token).ConfigureAwait(false))
            {
                await BindPlacementAsync(run, tier, tenant, reader.GetGuid(0), reader.GetGuid(1), limit.Token).ConfigureAwait(false);
                count++;
            }
        }

        return count;
    }

    private static async Task SeedStaffGrantsAsync(RunSettings run, CancellationToken token)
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
        using var response = await http.PostAsync("/realms/master/protocol/openid-connect/token", bootstrap, token).ConfigureAwait(false);
        _ = response.EnsureSuccessStatusCode();
        using var payload = await JsonDocument.ParseAsync(
            await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false),
            cancellationToken: token).ConfigureAwait(false);
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", payload.RootElement.GetProperty("access_token").GetString());
        var issuer = (run.Issuer + "/realms/" + RunSettings.AdminRealm).TrimEnd('/');
        var orders = new NpgsqlConnection(run.ServiceDatabase("orders", migrate: true));
        await using var lifetime = orders.ConfigureAwait(false);
        await orders.OpenAsync(token).ConfigureAwait(false);
        var expected = new HashSet<(string Issuer, string Subject, string TenantId, string Permission)>();
        foreach (var tier in new[] { "shared", "dedicated" })
        {
            var tenantId = run.Tenants[tier].ToString("D");
            var staff = await UserIdAsync(http, tier + "-staff", token).ConfigureAwait(false);
            var reader = await UserIdAsync(http, tier + "-reader", token).ConfigureAwait(false);
            foreach (var permission in new[] { "CommerceOrdersRead", "CommerceOrdersDecide", "CommercePlacementRecord" })
            {
                await GrantAsync(orders, issuer, staff, tenantId, permission, token).ConfigureAwait(false);
                _ = expected.Add((issuer, staff, tenantId, permission));
            }

            await GrantAsync(orders, issuer, reader, tenantId, "CommerceOrdersRead", token).ConfigureAwait(false);
            _ = expected.Add((issuer, reader, tenantId, "CommerceOrdersRead"));
        }

        var actual = await GrantsAsync(orders, token).ConfigureAwait(false);
        if (!actual.SetEquals(expected))
        {
            throw new InvalidOperationException("Synthetic Aspire staff grants did not match the approved fixture roster.");
        }
    }

    private static async Task<string> UserIdAsync(HttpClient http, string username, CancellationToken token)
    {
        var path = "/admin/realms/" + RunSettings.AdminRealm + "/users?exact=true&username=" + Uri.EscapeDataString(username);
        using var response = await http.GetAsync(path, token).ConfigureAwait(false);
        _ = response.EnsureSuccessStatusCode();
        using var document = await JsonDocument.ParseAsync(
            await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false),
            cancellationToken: token).ConfigureAwait(false);
        var users = document.RootElement.EnumerateArray().ToArray();
        return users.Length == 1
            && string.Equals(users[0].GetProperty("username").GetString(), username, StringComparison.Ordinal)
            && users[0].TryGetProperty("id", out var id)
            && id.GetString() is { Length: > 0 } subject
                ? subject
                : throw new InvalidOperationException("The disposable Aspire staff user is missing.");
    }

    private static async Task GrantAsync(
        NpgsqlConnection connection,
        string issuer,
        string subject,
        string tenantId,
        string permission,
        CancellationToken token)
    {
        const string sql = "SELECT orders_authorization.grant_staff_permission($1, $2, $3, $4, $5, $6)";
        var command = new NpgsqlCommand(sql, connection);
        await using var lifetime = command.ConfigureAwait(false);
        _ = command.Parameters.AddWithValue(FixtureActor);
        _ = command.Parameters.AddWithValue(FixtureReason);
        _ = command.Parameters.AddWithValue(issuer);
        _ = command.Parameters.AddWithValue(subject);
        _ = command.Parameters.AddWithValue(tenantId);
        _ = command.Parameters.AddWithValue(permission);
        _ = await command.ExecuteScalarAsync(token).ConfigureAwait(false);
    }

    private static async Task<HashSet<(string Issuer, string Subject, string TenantId, string Permission)>> GrantsAsync(
        NpgsqlConnection connection,
        CancellationToken token)
    {
        const string sql = "SELECT \"Issuer\", \"Subject\", \"TenantId\", \"Permission\" FROM orders_authorization.\"StaffGrants\"";
        var command = new NpgsqlCommand(sql, connection);
        await using var lifetime = command.ConfigureAwait(false);
        var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        await using var readerLifetime = reader.ConfigureAwait(false);
        var grants = new HashSet<(string Issuer, string Subject, string TenantId, string Permission)>();
        while (await reader.ReadAsync(token).ConfigureAwait(false))
        {
            _ = grants.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3)));
        }

        return grants;
    }

    private static async Task BindPlacementAsync(RunSettings run, string tier, Guid tenantId, Guid orderId, Guid subscriptionId, CancellationToken token)
    {
        var marker = run.Placements[tier].ToString("D");
        _ = await MarkerAsync(run, tier, tenantId, orderId, subscriptionId, marker, token).ConfigureAwait(false);
        if (string.Equals(tier, "dedicated", StringComparison.Ordinal))
        {
            while (!await MarkerAsync(run, "standby", tenantId, orderId, subscriptionId, marker, token).ConfigureAwait(false))
            {
                await Task.Delay(TimeSpan.FromMilliseconds(250), token).ConfigureAwait(false);
            }
        }
    }

    private static async Task<bool> MarkerAsync(RunSettings run, string target, Guid tenantId, Guid orderId, Guid subscriptionId, string marker, CancellationToken token)
    {
        const string insert = "INSERT INTO teck_commerce.placement_binding (tenant_id, order_id, subscription_id, placement_id) VALUES ($1,$2,$3,$4) ON CONFLICT DO NOTHING RETURNING true";
        const string replay = "SELECT pg_is_in_recovery() FROM teck_commerce.placement_binding WHERE tenant_id=$1 AND order_id=$2 AND subscription_id=$3 AND placement_id=$4";
        var connection = new NpgsqlConnection(run.Database("placement", target));
        await using var lifetime = connection.ConfigureAwait(false);
        await connection.OpenAsync(token).ConfigureAwait(false);
        var command = string.Equals(target, "standby", StringComparison.Ordinal) ? new NpgsqlCommand(replay, connection) : new NpgsqlCommand(insert, connection);
        await using var commandLifetime = command.ConfigureAwait(false);
        _ = command.Parameters.AddWithValue(tenantId);
        _ = command.Parameters.AddWithValue(orderId);
        _ = command.Parameters.AddWithValue(subscriptionId);
        _ = command.Parameters.AddWithValue(marker);
        return await command.ExecuteScalarAsync(token).ConfigureAwait(false) is true;
    }

    private static async Task WaitForPlacementAsync(string connectionString, bool standby, CancellationToken token)
    {
        while (true)
        {
            object? scalar;
            try
            {
                var placement = new NpgsqlConnection(connectionString);
                await using var placementLifetime = placement.ConfigureAwait(false);
                await placement.OpenAsync(token).ConfigureAwait(false);
                var verify = new NpgsqlCommand("SELECT pg_is_in_recovery() FROM pg_stat_ssl WHERE pid = pg_backend_pid() AND ssl", placement);
                await using var queryLifetime = verify.ConfigureAwait(false);
                scalar = await verify.ExecuteScalarAsync(token).ConfigureAwait(false);
            }
            catch (Exception error) when (error is NpgsqlException { IsTransient: true } or TimeoutException or SocketException)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(500), token).ConfigureAwait(false);
                continue;
            }

            if (scalar is not bool replica || replica != standby)
            {
                throw new InvalidOperationException("Invalid placement database role or TLS session.");
            }

            return;
        }
    }

    private static async Task<IConnection> ConnectBrokerAsync(ConnectionFactory factory, CancellationToken token)
    {
        while (true)
        {
            try
            {
                return await factory.CreateConnectionAsync(token).ConfigureAwait(false);
            }
            catch (Exception error) when (error is BrokerUnreachableException or ConnectFailureException or TimeoutException or SocketException)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(500), token).ConfigureAwait(false);
            }
        }
    }

    private static async Task DeclareAsync(RunSettings run, CancellationToken token)
    {
        const string dead = "wolverine-dead-letter-queue";
        var factory = new ConnectionFactory { Uri = new Uri(run.Broker), RequestedConnectionTimeout = TimeSpan.FromSeconds(2) };
        var connection = await ConnectBrokerAsync(factory, token).ConfigureAwait(false);
        await using var lifetime = connection.ConfigureAwait(false);
        var channel = await connection.CreateChannelAsync(cancellationToken: token).ConfigureAwait(false);
        await using var channelLifetime = channel.ConfigureAwait(false);
        var args = new Dictionary<string, object?>(StringComparer.Ordinal) { ["x-dead-letter-exchange"] = dead };
        foreach (var name in new[] { dead, "commerce.license-desired.v1", "commerce.license-state.v1" })
        {
            await channel.ExchangeDeclareAsync(name, ExchangeType.Fanout, durable: true, cancellationToken: token).ConfigureAwait(false);
            _ = await channel.QueueDeclareAsync(name, durable: true, exclusive: false, autoDelete: false, arguments: string.Equals(name, dead, StringComparison.Ordinal) ? null : args, cancellationToken: token).ConfigureAwait(false);
            await channel.QueueBindAsync(name, name, name, cancellationToken: token).ConfigureAwait(false);
        }
    }
}
