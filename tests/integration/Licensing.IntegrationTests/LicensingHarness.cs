#pragma warning disable MA0004, VSTHRD111
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
using SharedKernel.Infrastructure.Auth;
using Teck.Cloud.Commerce.Contracts;
using Teck.Cloud.Commerce.Licensing.V2;
using Testcontainers.PostgreSql;
using Wolverine.Util;
using LicensingApi = Teck.Cloud.Commerce.Licensing.V2.Licensing;
using LicensingHostApi = Teck.Cloud.Commerce.Licensing.Host.LicensingHost;

namespace Licensing.IntegrationTests;

/// <summary>Owns one Licensing primary, broker, Redis instance, and the two private HTTP/2 processes.</summary>
internal sealed class LicensingHarness : IAsyncDisposable
{
    private const string GrantByEvent = "SELECT count(*) FROM licensing.license_grants WHERE source_message_id = $1 AND state = 'active'";
    private const string CommittedSnapshot =
        "SELECT jsonb_build_object(\n" +
        "    'generation', jsonb_build_array(generation.xmin::text, to_jsonb(generation)),\n" +
        "    'grants', (SELECT jsonb_agg(jsonb_build_array(grant_row.xmin::text, to_jsonb(grant_row)) ORDER BY grant_row.id)\n" +
        "               FROM licensing.license_grants AS grant_row\n" +
        "               WHERE grant_row.tenant_id = $1 AND grant_row.order_id = $2 AND grant_row.subscription_id = $3))::text\n" +
        "FROM licensing.license_generations AS generation\n" +
        "WHERE generation.tenant_id = $1 AND generation.order_id = $2 AND generation.subscription_id = $3";

    /// <summary>Observes inserts transactionally before Wolverine deletes sent outbox rows, without retaining payloads.</summary>
    private const string ObserveOutboxInserts =
        "CREATE TABLE licensing_messages.observed_outbox_inserts (message_type text NOT NULL);\n" +
        "CREATE FUNCTION licensing_messages.observe_outbox_insert() RETURNS trigger LANGUAGE plpgsql AS $$\n" +
        "BEGIN\n" +
        "    INSERT INTO licensing_messages.observed_outbox_inserts (message_type) VALUES (NEW.message_type);\n" +
        "    RETURN NEW;\n" +
        "END;\n" +
        "$$;\n" +
        "CREATE TRIGGER observe_outbox_insert AFTER INSERT ON licensing_messages.wolverine_outgoing_envelopes\n" +
        "FOR EACH ROW EXECUTE FUNCTION licensing_messages.observe_outbox_insert();";

    private const string HandledInboxRows =
        "SELECT count(*) FROM licensing_messages.wolverine_incoming_envelopes WHERE id = $1 AND status = 'Handled'";

    private const string StateEventInserts =
        "SELECT count(*) FROM licensing_messages.observed_outbox_inserts WHERE message_type = $1";

    private const string PendingStateEventRows =
        "SELECT count(*) FROM licensing_messages.wolverine_outgoing_envelopes WHERE message_type = $1";

    private static readonly TimeSpan DeliveryTimeout = TimeSpan.FromSeconds(30);
    private readonly CommerceRabbitMqFixture _rabbit = new();
    private readonly CommerceRedisFixture _redis = new();
    private readonly CommerceKeycloakFixture _keycloak;
    private readonly PostgresPrimary _postgres = new();
    private readonly LicensingAccessObserver? _accessObserver;
    private OwnedLoopbackListener? _ordersListener;
    private OwnedLoopbackListener? _licensingListener;
    private CommerceHost? _ordersHost;
    private CommerceHost? _licensingHost;
    private WebApplication? _fallback;
    private GrpcChannel? _channel;
    private LicensingApi.LicensingClient _client = null!;

    private LicensingHarness(CommerceKeycloakFixture keycloak, LicensingAccessObserver? accessObserver)
    {
        _keycloak = keycloak;
        _accessObserver = accessObserver;
    }

    internal CommerceKeyRing Keys { get; } = new();

    internal OrdersAuthority Orders { get; } = new();

    internal LicensingClock Clock { get; } = new();

    internal HostLogCapture Logs { get; } = new();

    internal LicensingStoreObserver Store { get; } = new();

    internal string Database => _postgres.ConnectionString;

    internal Uri Address => _licensingListener?.Address ?? BoundLoopback.Read(_fallback!, Uri.UriSchemeHttp);

    internal WebApplication Application => _licensingHost?.Application ?? _fallback ?? throw new InvalidOperationException("Licensing is not running.");

    /// <inheritdoc/>
    public ValueTask DisposeAsync()
    {
        _channel?.Dispose();
        return CommerceFixtureCleanup.DisposeAsync(
            _licensingHost, _fallback, _ordersHost, _licensingListener, _ordersListener, _redis, _rabbit, _postgres);
    }

    internal static async Task<LicensingHarness> StartAsync(
        CommerceKeycloakFixture keycloak,
        CancellationToken cancellationToken,
        LicensingAccessObserver? accessObserver = null,
        bool privateListener = true)
    {
        var harness = new LicensingHarness(keycloak, accessObserver);
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        startup.CancelAfter(TimeSpan.FromMinutes(3));
        try
        {
            await harness.StartAsync(privateListener, startup.Token).ConfigureAwait(false);
            return harness;
        }
        catch (Exception failure)
        {
            await CommerceFixtureCleanup.AfterFailureAsync(failure, harness).ConfigureAwait(false);
            throw;
        }
    }

    internal static Metadata Headers(string? token, Binding binding, uint revision)
    {
        var tenant = binding.TenantId.ToString("D");
        var headers = new Metadata
        {
            { CommerceAuth.TenantMetadataKey, tenant },
            { CommerceAuth.TenantBindingMetadataKey, tenant },
            { CommerceAuth.OrderBindingMetadataKey, binding.OrderId.ToString("D") },
            { CommerceAuth.SubscriptionBindingMetadataKey, binding.SubscriptionId.ToString("D") },
            { CommerceAuth.DesiredRevisionBindingMetadataKey, revision.ToString(CultureInfo.InvariantCulture) },
        };
        if (token is not null)
        {
            headers.Add("authorization", "Bearer " + token);
        }

        return headers;
    }

    internal static string[] CommonArguments(string database, string broker, string redis, string tenantReaderSecret) =>
    [
        Arg("ConnectionStrings:LicensingWrite", database),
        Arg("ConnectionStrings:LicensingRead", database),
        Arg("ConnectionStrings:rabbitmq", broker),
        Arg("ConnectionStrings:redis", redis),
        "--CommerceLicensing:Redis:Standalone=true",
        Arg("Commerce:Identity:TenantReaderSecret", tenantReaderSecret),
    ];

    internal static string[] IdentityArguments(Uri server, Uri issuer, Uri tokenEndpoint, string secret) =>
    [
        Arg("Commerce:Identity:ServerUrl", server.ToString()),
        Arg("Commerce:Identity:Realm", CommerceTestConfiguration.RealmName),
        Arg("Commerce:Identity:PublicIssuer", issuer.ToString()),
        Arg("Commerce:Identity:Transport", CommerceTestConfiguration.IsolatedDevelopment),
        Arg("Commerce:Identity:TokenEndpoint", tokenEndpoint.ToString()),
        Arg("Commerce:Identity:ClientId", CommerceAuth.LicensingWorkloadClientId),
        Arg("Commerce:Identity:ClientSecret", secret),
        Arg("Commerce:Identity:InternalClientIds:0", CommerceAuth.OrdersWorkloadClientId),
    ];

    internal static string Arg(string key, string value) => CommerceTestConfiguration.Argument(key, value);

    internal Task<string> WorkloadTokenAsync(CancellationToken cancellationToken) =>
        TokenAsync(_keycloak.OrdersWorkloadClientId, _keycloak.OrdersWorkloadClientSecret, CommerceAuth.LicensingGrpcAudience, cancellationToken);

    internal Task<string> WrongAudienceTokenAsync(CancellationToken cancellationToken) =>
        TokenAsync(_keycloak.LicensingWorkloadClientId, _keycloak.InternalClientSecret, CommerceAuth.OrdersGrpcAudience, cancellationToken);

    internal Task<GetCurrentLicenseResponse> ReadAsync(Binding binding, uint revision, Metadata headers, CancellationToken cancellationToken)
    {
        var request = new GetCurrentLicenseRequest
        {
            TenantId = binding.TenantId.ToString("D"),
            OrderId = binding.OrderId.ToString("D"),
            SubscriptionId = binding.SubscriptionId.ToString("D"),
            DesiredRevision = revision,
        };
        return _client.GetCurrentLicenseAsync(request, headers, deadline: DateTime.UtcNow.AddSeconds(15), cancellationToken: cancellationToken).ResponseAsync;
    }

    internal Task<VerifyLicenseResponse> VerifyAsync(Binding binding, string document, Metadata headers, CancellationToken cancellationToken)
    {
        var request = new VerifyLicenseRequest
        {
            ExpectedTenantId = binding.TenantId.ToString("D"),
            ExpectedSubscriptionId = binding.SubscriptionId.ToString("D"),
            Document = document,
        };
        return _client.VerifyLicenseAsync(request, headers, deadline: DateTime.UtcNow.AddSeconds(15), cancellationToken: cancellationToken).ResponseAsync;
    }

    internal Task StopOrdersAsync(CancellationToken cancellationToken) => _ordersHost!.StopAsync(cancellationToken);

    internal Task RestartOrdersAsync(CancellationToken cancellationToken)
    {
        Orders.Respond(new OrdersAuthority.Reply(Eligible: true));
        return _ordersHost!.RestartAsync(cancellationToken);
    }

    internal Task RestartLicensingAsync(
        string keyId, IReadOnlyList<(string Key, string Value)> ring, CancellationToken cancellationToken) =>
        _licensingHost!.RestartAsync(Arguments(keyId, ring), cancellationToken);

    internal async Task IssueAsync(Binding binding, uint revision, CancellationToken cancellationToken, DateTimeOffset? expiresAt = null)
    {
        var message = CreateDesired(binding, Guid.NewGuid(), revision, enabled: true, expiresAt ?? Clock.GetUtcNow().AddHours(1));
        await PublishDesiredAsync(message, cancellationToken).ConfigureAwait(false);
        await BoundedWait.UntilAsync(
            async token => await Db.ScalarAsync(Database, GrantByEvent, token, message.MessageId).ConfigureAwait(false) == 1,
            DeliveryTimeout,
            "Licensing did not commit the active grant from the desired event.",
            cancellationToken).ConfigureAwait(false);
    }

    internal LicenseDesiredEvent CreateDesired(Binding binding, Guid messageId, uint revision, bool enabled, DateTimeOffset? expiresAt) =>
        new(messageId, Clock.GetUtcNow(), binding.TenantId, binding.OrderId, binding.SubscriptionId, revision, enabled, CommerceMessaging.SharedTier, [], expiresAt);

    internal Task WaitForInboxHandledAsync(Guid messageId, CancellationToken cancellationToken) =>
        BoundedWait.UntilAsync(
            async token => await Db.ScalarAsync(Database, HandledInboxRows, token, messageId).ConfigureAwait(false) == 1,
            DeliveryTimeout,
            $"Licensing did not handle desired envelope {messageId:D}.",
            cancellationToken);

    internal Task<long> InboxRowCountAsync(Guid messageId, CancellationToken cancellationToken) =>
        Db.ScalarAsync(Database, "SELECT count(*) FROM licensing_messages.wolverine_incoming_envelopes WHERE id = $1", cancellationToken, messageId);

    internal Task<long> InboxRowCountAsync(CancellationToken cancellationToken) =>
        Db.ScalarAsync(Database, "SELECT count(*) FROM licensing_messages.wolverine_incoming_envelopes", cancellationToken);

    internal int DuplicateDiscardCount(Guid messageId)
    {
        var marker = $"Discarding a duplicate delivery of envelope {messageId:D}";
        return Logs.AllMessages().Count(message => message.Contains(marker, StringComparison.OrdinalIgnoreCase));
    }

    internal Task WaitForDuplicateDiscardAsync(Guid messageId, int previousCount, CancellationToken cancellationToken) =>
        BoundedWait.UntilAsync(
            _ => Task.FromResult(DuplicateDiscardCount(messageId) > previousCount),
            DeliveryTimeout,
            $"Licensing did not discard duplicate envelope {messageId:D}.",
            cancellationToken);

    internal Task<string?> ReadCommittedSnapshotAsync(Binding binding, CancellationToken cancellationToken) =>
        Db.TextAsync(Database, CommittedSnapshot, cancellationToken, binding.TenantId.ToString("D"), binding.OrderId, binding.SubscriptionId);

    internal Task ObserveOutboxInsertsAsync(CancellationToken cancellationToken) =>
        Db.ExecuteAsync(Database, ObserveOutboxInserts, cancellationToken);

    internal Task<long> CommittedStateEventInsertsAsync(CancellationToken cancellationToken) =>
        Db.ScalarAsync(Database, StateEventInserts, cancellationToken, typeof(LicenseStateEvent).ToMessageTypeName());

    internal Task<long> PendingStateEventsAsync(CancellationToken cancellationToken) =>
        Db.ScalarAsync(Database, PendingStateEventRows, cancellationToken, typeof(LicenseStateEvent).ToMessageTypeName());

    internal Task WaitForStateOutboxDrainAsync(CancellationToken cancellationToken) =>
        BoundedWait.UntilAsync(
            async token => await PendingStateEventsAsync(token).ConfigureAwait(false) == 0,
            DeliveryTimeout,
            "Licensing did not drain its state-event outbox.",
            cancellationToken);

    internal async Task PublishDesiredAsync(LicenseDesiredEvent message, CancellationToken cancellationToken)
    {
        var connection = await new ConnectionFactory { Uri = _rabbit.Uri }.CreateConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var connectionLifetime = connection.ConfigureAwait(false);
        var channel = await connection.CreateChannelAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        await using var channelLifetime = channel.ConfigureAwait(false);
        var properties = new BasicProperties
        {
            MessageId = message.MessageId.ToString("D"),
            Type = typeof(LicenseDesiredEvent).ToMessageTypeName(),
            ContentType = "application/json",
            Persistent = true,
            Headers = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["tenant-id"] = message.TenantId.ToString("D"),
                ["wolverine-protocol-version"] = "1.0",
            },
        };
        await channel.BasicPublishAsync(CommerceMessaging.LicenseDesired, CommerceMessaging.LicenseDesired, mandatory: true, properties, JsonSerializer.SerializeToUtf8Bytes(message), cancellationToken).ConfigureAwait(false);
    }

    private async Task StartAsync(bool privateListener, CancellationToken cancellationToken)
    {
        await Task.WhenAll(_postgres.StartContainerAsync(cancellationToken), _rabbit.InitializeAsync().AsTask(), _redis.InitializeAsync().AsTask()).ConfigureAwait(false);
        await LicensingHostApi.MigrateAsync(["--migrate", Arg("ConnectionStrings:LicensingWrite", Database)], cancellationToken).ConfigureAwait(false);
        var ordersListener = await OwnedLoopbackListener.AllocateAsync(cancellationToken).ConfigureAwait(false);
        _ordersListener = ordersListener;
        _ordersHost = await CommerceHost.StartAsync(_ => Orders.Build(ordersListener), [], httpAddress: null, grpcAddress: ordersListener.Address, cancellationToken).ConfigureAwait(false);
        if (privateListener)
        {
            var listener = await OwnedLoopbackListener.AllocateAsync(cancellationToken).ConfigureAwait(false);
            _licensingListener = listener;
            _licensingHost = await CommerceHost.StartAsync(args => Build(args, listener), Arguments("K1", Keys.Initial()), httpAddress: null, grpcAddress: listener.Address, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            var fallback = Build(Arguments("K1", Keys.Initial()), listener: null);
            _fallback = fallback;
            await fallback.StartAsync(cancellationToken).ConfigureAwait(false);
        }

        _channel = GrpcChannel.ForAddress(Address);
        _client = new LicensingApi.LicensingClient(_channel);
    }

    private WebApplication Build(string[] args, OwnedLoopbackListener? listener)
    {
        _ = Logs.BeginStart();
        return LicensingHostApi.Build(args, services =>
        {
            if (listener is not null)
            {
                OwnedLoopbackListener.Attach(services, listener);
            }

            _ = services.RemoveAll<TimeProvider>();
            _ = services.AddSingleton<TimeProvider>(Clock);
            _ = services.AddSingleton<ILoggerFactory>(_ => LoggerFactory.Create(logging => logging
                .SetMinimumLevel(LogLevel.Information)
                .AddProvider(Logs)));
            Store.Attach(services);
            _accessObserver?.Attach(services);
        });
    }

    private string[] Arguments(string keyId, IReadOnlyList<(string Key, string Value)> ring) =>
    [
        .. CommonArguments(Database, _rabbit.Uri.ToString(), _redis.ConnectionString, _keycloak.TenantReaderSecret),
        Arg("environment", CommerceTestConfiguration.HostEnvironment),
        Arg("Commerce:ServiceTransport", CommerceTestConfiguration.IsolatedDevelopment),
        Arg("CommerceOrders:GrpcAddress", _ordersListener!.Address.ToString()),
        Arg("CommerceLicensing:ActiveKeyId", keyId),
        .. ListenerArguments(),
        .. IdentityArguments(_keycloak.ServerUrl, _keycloak.Issuer, _keycloak.TokenEndpoint, _keycloak.InternalClientSecret),
        .. ring.Select(entry => Arg(entry.Key, entry.Value)),
    ];

    private string[] ListenerArguments() => _licensingListener is { } listener
        ? [Arg("CommerceLicensing:Grpc:ListenUrl", listener.Address.ToString()), "--CommerceLicensing:Grpc:CleartextHttp2=true"]
        : ["--Kestrel:Endpoints:Fallback:Url=http://127.0.0.1:0", "--Kestrel:Endpoints:Fallback:Protocols=Http2"];

    private async Task<string> TokenAsync(string clientId, string secret, string audience, CancellationToken cancellationToken)
    {
        using var handler = new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false };
        using var http = new HttpClient(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        var client = new OAuthTokenClient(http, new OAuthClientOptions
        {
            TokenEndpoint = _keycloak.TokenEndpoint,
            ClientId = clientId,
            ClientSecret = secret,
            Transport = IdentityTransport.IsolatedDevelopment,
        });
        return (await client.ClientCredentialsAsync(audience, cancellationToken).ConfigureAwait(false)).AccessToken;
    }

    internal sealed record Binding(Guid TenantId, Guid OrderId, Guid SubscriptionId)
    {
        internal static Binding Create(Guid tenantId) => new(tenantId, Guid.NewGuid(), Guid.NewGuid());
    }

    internal sealed class LicensingClock : TimeProvider
    {
        private long _offsetTicks;

        /// <inheritdoc/>
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow.AddTicks(Interlocked.Read(ref _offsetTicks));

        internal void Advance(TimeSpan offset) => Interlocked.Add(ref _offsetTicks, offset.Ticks);
    }

    private sealed class PostgresPrimary : IAsyncDisposable
    {
        private PostgreSqlContainer? _container;

        internal string ConnectionString => _container!.GetConnectionString();

        public ValueTask DisposeAsync() => _container?.DisposeAsync() ?? ValueTask.CompletedTask;

        internal Task StartContainerAsync(CancellationToken cancellationToken)
        {
            _container = new PostgreSqlBuilder("dhi.io/postgres:18.7-alpine@sha256:8bffc47fc01fbad9a7346bb6ec483363bbf1731bf21e2981e4f18630a10bac75")
                .WithDatabase("licensing").WithUsername("licensing").WithPassword(RandomNumberGenerator.GetHexString(48))
                .Build();
            return _container.StartAsync(cancellationToken);
        }
    }
}
