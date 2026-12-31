#pragma warning disable RCS1140
using System.Globalization;
using System.Text;
using Npgsql;
using NpgsqlTypes;
using RabbitMQ.Client;
using Teck.Cloud.Commerce.Contracts;
using Wolverine;
using Wolverine.Runtime.Serialization;

namespace Commerce.IntegrationTests.Infrastructure;

/// <summary>
/// Owns uniquely named RabbitMQ capture queues and temporary PostgreSQL outbox mirrors for one test.
/// Capture mirrors observe committed outbox rows without changing production routing or serialization.
/// </summary>
internal sealed class CommerceMessageCapture
{
    private const string OrdersSchema = "orders_messaging";
    private const string LicensingSchema = "licensing_messages";

    private readonly IConnection _connection;
    private readonly IChannel _channel;
    private readonly string _ordersConnection;
    private readonly string _licensingConnection;
    private readonly string _suffix;
    private int _disposed;

    private CommerceMessageCapture(
        IConnection connection,
        IChannel channel,
        string ordersConnection,
        string licensingConnection,
        string suffix,
        string desiredQueue,
        string stateQueue)
    {
        _connection = connection;
        _channel = channel;
        _ordersConnection = ordersConnection;
        _licensingConnection = licensingConnection;
        _suffix = suffix;
        DesiredQueue = desiredQueue;
        StateQueue = stateQueue;
    }

    /// <summary>Gets the unique capture queue bound to the desired exchange.</summary>
    internal string DesiredQueue { get; }

    /// <summary>Gets the unique capture queue bound to the state exchange.</summary>
    internal string StateQueue { get; }

    private string CaptureTable => "commerce_outbox_capture_" + _suffix;

    private string CaptureFunction => "commerce_outbox_capture_fn_" + _suffix;

    private string CaptureTrigger => "commerce_outbox_capture_trg_" + _suffix;

    /// <summary>Declares capture queues and installs temporary outbox mirrors before activation.</summary>
    /// <param name="stack">The running commerce stack.</param>
    /// <param name="cancellationToken">Operation cancellation.</param>
    /// <returns>The capture resources to dispose after the test.</returns>
    internal static async Task<CommerceMessageCapture> StartAsync(CommerceStack stack, CancellationToken cancellationToken)
    {
        var suffix = Guid.NewGuid().ToString("N");
        var desiredQueue = "commerce-capture-desired-" + suffix;
        var stateQueue = "commerce-capture-state-" + suffix;
        var connection = await new ConnectionFactory { Uri = stack.Rabbit.Uri }.CreateConnectionAsync(cancellationToken).ConfigureAwait(false);
        IChannel? channel = null;
        CommerceMessageCapture? capture = null;
        try
        {
            channel = await connection.CreateChannelAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
            await DeclareCaptureQueueAsync(channel, CommerceMessaging.LicenseDesired, desiredQueue, cancellationToken).ConfigureAwait(false);
            await DeclareCaptureQueueAsync(channel, CommerceMessaging.LicenseState, stateQueue, cancellationToken).ConfigureAwait(false);
            capture = new CommerceMessageCapture(
                connection,
                channel,
                stack.Postgres.Orders.ConnectionString,
                stack.Postgres.Licensing.ConnectionString,
                suffix,
                desiredQueue,
                stateQueue);
            await capture.InstallOutboxCaptureAsync(OrdersSchema, cancellationToken).ConfigureAwait(false);
            await capture.InstallOutboxCaptureAsync(LicensingSchema, cancellationToken).ConfigureAwait(false);
            return capture;
        }
        catch
        {
            if (capture is not null)
            {
                await capture.DisposeAsync().ConfigureAwait(false);
            }
            else
            {
                if (channel is not null)
                {
                    await channel.DisposeAsync().ConfigureAwait(false);
                }

                await connection.DisposeAsync().ConfigureAwait(false);
            }

            throw;
        }
    }

    /// <summary>Returns whether a capture queue has received at least one baseline message.</summary>
    /// <param name="queue">The capture queue name.</param>
    /// <param name="cancellationToken">Operation cancellation.</param>
    /// <returns>True when the queue is non-empty.</returns>
    internal async Task<bool> HasMessagesAsync(string queue, CancellationToken cancellationToken) =>
        await _channel.MessageCountAsync(queue, cancellationToken).ConfigureAwait(false) > 0;

    /// <summary>Drains all currently available broker envelopes from a capture queue.</summary>
    /// <param name="queue">The capture queue name.</param>
    /// <param name="exchange">The exchange that produced the queue bindings.</param>
    /// <param name="cancellationToken">Operation cancellation.</param>
    /// <returns>The captured broker envelopes.</returns>
    internal async Task<IReadOnlyList<CapturedBrokerMessage>> DrainBrokerAsync(
        string queue,
        string exchange,
        CancellationToken cancellationToken)
    {
        var messages = new List<CapturedBrokerMessage>();
        while (true)
        {
            var delivery = await _channel.BasicGetAsync(queue, autoAck: true, cancellationToken).ConfigureAwait(false);
            if (delivery is null)
            {
                return messages;
            }

            messages.Add(ToCaptured(exchange, delivery));
        }
    }

    /// <summary>Reads every mirrored committed outbox envelope of a message type.</summary>
    /// <param name="orders">True for the Orders message schema; false for Licensing.</param>
    /// <param name="messageType">The Wolverine message type name.</param>
    /// <param name="cancellationToken">Operation cancellation.</param>
    /// <returns>The persisted outbox envelopes.</returns>
    internal async Task<IReadOnlyList<PersistedOutboxEnvelope>> ReadOutboxAsync(
        bool orders,
        string messageType,
        CancellationToken cancellationToken)
    {
        var (connectionString, schema) = orders
            ? (Connection: _ordersConnection, Schema: OrdersSchema)
            : (Connection: _licensingConnection, Schema: LicensingSchema);
        var connection = new NpgsqlConnection(connectionString);
        await using var connectionLifetime = connection.ConfigureAwait(false);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        var command = connection.CreateCommand();
        await using var commandLifetime = command.ConfigureAwait(false);
#pragma warning disable CA2100 // Identifiers are generated test constants; only the message type is parameterized.
        command.CommandText = $"SELECT id, message_type, body FROM {schema}.{CaptureTable} WHERE message_type = @messageType ORDER BY captured_at";
#pragma warning restore CA2100
        _ = command.Parameters.AddWithValue(nameof(messageType), messageType);
        var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        await using var readerLifetime = reader.ConfigureAwait(false);
        var envelopes = new List<PersistedOutboxEnvelope>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var id = reader.GetGuid(0);
            var type = reader.GetString(1);
            var body = await reader.GetFieldValueAsync<byte[]>(2, cancellationToken).ConfigureAwait(false);
            envelopes.Add(new PersistedOutboxEnvelope(id, type, EnvelopeSerializer.Deserialize(body)));
        }

        return envelopes;
    }

    /// <summary>Counts committed outbox envelopes retained by the mirror.</summary>
    /// <param name="orders">True for the Orders message schema; false for Licensing.</param>
    /// <param name="cancellationToken">Operation cancellation.</param>
    /// <returns>The retained committed outbox envelope count.</returns>
    internal async Task<long> CountOutboxAsync(bool orders, CancellationToken cancellationToken)
    {
        var (connectionString, schema) = orders
            ? (Connection: _ordersConnection, Schema: OrdersSchema)
            : (Connection: _licensingConnection, Schema: LicensingSchema);
        var connection = new NpgsqlConnection(connectionString);
        await using var connectionLifetime = connection.ConfigureAwait(false);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        var command = connection.CreateCommand();
        await using var commandLifetime = command.ConfigureAwait(false);
#pragma warning disable CA2100 // The schema and capture table are generated test identifiers with no external input.
        command.CommandText = $"SELECT count(*) FROM {schema}.{CaptureTable}";
#pragma warning restore CA2100
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture);
    }

    /// <summary>Reads one captured outbox row by identity, retaining its exact message type and body bytes.</summary>
    /// <param name="orders">True for the Orders message schema; false for Licensing.</param>
    /// <param name="envelopeId">The persisted envelope identity.</param>
    /// <param name="cancellationToken">Operation cancellation.</param>
    /// <returns>The retained identity, message type and body bytes, or null when nothing was captured.</returns>
    internal async Task<(Guid Id, string MessageType, byte[] Body)?> ReadCapturedOutboxAsync(
        bool orders,
        Guid envelopeId,
        CancellationToken cancellationToken)
    {
        var (connectionString, schema) = orders
            ? (Connection: _ordersConnection, Schema: OrdersSchema)
            : (Connection: _licensingConnection, Schema: LicensingSchema);
        var connection = new NpgsqlConnection(connectionString);
        await using var connectionLifetime = connection.ConfigureAwait(false);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        var command = connection.CreateCommand();
        await using var commandLifetime = command.ConfigureAwait(false);
#pragma warning disable CA2100 // Identifiers are generated test constants; only the envelope id is parameterized.
        command.CommandText = $"SELECT message_type, body FROM {schema}.{CaptureTable} WHERE id = @id";
#pragma warning restore CA2100
        _ = command.Parameters.AddWithValue("id", envelopeId);
        var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        await using var readerLifetime = reader.ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        var messageType = reader.GetString(0);
        var body = await reader.GetFieldValueAsync<byte[]>(1, cancellationToken).ConfigureAwait(false);
        return (envelopeId, messageType, body);
    }

    /// <summary>Replays the exact baseline broker bytes and properties.</summary>
    /// <param name="message">The captured broker envelope.</param>
    /// <param name="cancellationToken">Operation cancellation.</param>
    /// <returns>The publish task.</returns>
    /// <exception cref="InvalidOperationException">The captured envelope has no wire type or content type.</exception>
    internal Task ReplayBrokerAsync(CapturedBrokerMessage message, CancellationToken cancellationToken) =>
        PublishAsync(
            message.Exchange,
            message.EnvelopeId,
            message.MessageType ?? throw new InvalidOperationException("A captured broker envelope has no message type."),
            message.ContentType ?? throw new InvalidOperationException("A captured broker envelope has no content type."),
            message.Body,
            message.Headers,
            cancellationToken);

    /// <summary>Replays the persisted outbox envelope on the same exchange with unchanged identity and tenant.</summary>
    /// <param name="envelope">The mirrored committed outbox row.</param>
    /// <param name="tenantId">The validated tenant identity.</param>
    /// <param name="exchange">The explicit exchange for the event type.</param>
    /// <param name="cancellationToken">Operation cancellation.</param>
    /// <returns>The publish task.</returns>
    /// <exception cref="InvalidOperationException">The persisted envelope has no wire type, content type or payload.</exception>
    internal Task ReplayOutboxAsync(
        PersistedOutboxEnvelope envelope,
        Guid tenantId,
        string exchange,
        CancellationToken cancellationToken)
    {
        var headers = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var header in envelope.Envelope.Headers)
        {
            if (header.Value is not null)
            {
                headers[header.Key] = header.Value;
            }
        }

        headers["tenant-id"] = tenantId.ToString("D");
        _ = headers.TryAdd("wolverine-protocol-version", "1.0");
        return PublishAsync(
            exchange,
            envelope.Envelope.Id,
            envelope.Envelope.MessageType ?? throw new InvalidOperationException("The outbox envelope has no message type."),
            envelope.Envelope.ContentType ?? throw new InvalidOperationException("The outbox envelope has no content type."),
            envelope.Envelope.Data ?? throw new InvalidOperationException("The outbox envelope has no serialized payload."),
            headers,
            cancellationToken);
    }

    /// <summary>Stages an unchanged captured envelope as an unowned pending row in the real service outbox.</summary>
    /// <param name="orders">True for the Orders outbox; false for Licensing.</param>
    /// <param name="envelope">The decoded persisted envelope that fixes identity, destination and delivery metadata.</param>
    /// <param name="body">The exact persisted envelope bytes.</param>
    /// <param name="cancellationToken">Operation cancellation.</param>
    /// <returns>The staging task.</returns>
    /// <exception cref="InvalidOperationException">
    /// The captured envelope has no destination or message type, or the row was not inserted exactly once.
    /// </exception>
    internal async Task StageOutboxAsync(
        bool orders,
        Envelope envelope,
        byte[] body,
        CancellationToken cancellationToken)
    {
        var (connectionString, schema) = orders
            ? (Connection: _ordersConnection, Schema: OrdersSchema)
            : (Connection: _licensingConnection, Schema: LicensingSchema);
        var destination = envelope.Destination
            ?? throw new InvalidOperationException("The persisted envelope has no destination.");
        var messageType = envelope.MessageType
            ?? throw new InvalidOperationException("The persisted envelope has no message type.");
        var connection = new NpgsqlConnection(connectionString);
        await using var connectionLifetime = connection.ConfigureAwait(false);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        var command = connection.CreateCommand();
        await using var commandLifetime = command.ConfigureAwait(false);
#pragma warning disable CA2100 // The schema is a fixed test constant; every value is parameterized.
        command.CommandText = $"INSERT INTO {schema}.wolverine_outgoing_envelopes (body, id, owner_id, destination, deliver_by, attempts, message_type) VALUES (@body, @id, 0, @destination, @deliverBy, @attempts, @messageType)";
#pragma warning restore CA2100
        _ = command.Parameters.Add(new NpgsqlParameter(nameof(body), NpgsqlDbType.Bytea) { Value = body });
        _ = command.Parameters.Add(new NpgsqlParameter("id", NpgsqlDbType.Uuid) { Value = envelope.Id });
        _ = command.Parameters.Add(new NpgsqlParameter("destination", NpgsqlDbType.Text) { Value = destination.ToString() });
        _ = command.Parameters.Add(new NpgsqlParameter("deliverBy", NpgsqlDbType.TimestampTz) { Value = (object?)envelope.DeliverBy ?? DBNull.Value });
        _ = command.Parameters.Add(new NpgsqlParameter("attempts", NpgsqlDbType.Integer) { Value = envelope.Attempts });
        _ = command.Parameters.Add(new NpgsqlParameter("messageType", NpgsqlDbType.Text) { Value = messageType });
        var inserted = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        if (inserted != 1)
        {
            throw new InvalidOperationException("The unchanged captured outbox row was not staged exactly once.");
        }
    }

    /// <summary>Deletes this test's capture queues and temporary outbox mirror objects.</summary>
    /// <returns>The cleanup task.</returns>
    internal async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            _ = await _channel.QueueDeleteAsync(DesiredQueue, ifUnused: false, ifEmpty: false, cancellationToken: CancellationToken.None).ConfigureAwait(false);
            _ = await _channel.QueueDeleteAsync(StateQueue, ifUnused: false, ifEmpty: false, cancellationToken: CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            try
            {
                await DropOutboxCaptureAsync(_ordersConnection, OrdersSchema, CaptureTable, CaptureFunction, CaptureTrigger).ConfigureAwait(false);
            }
            finally
            {
                try
                {
                    await DropOutboxCaptureAsync(_licensingConnection, LicensingSchema, CaptureTable, CaptureFunction, CaptureTrigger).ConfigureAwait(false);
                }
                finally
                {
                    await _channel.DisposeAsync().ConfigureAwait(false);
                    await _connection.DisposeAsync().ConfigureAwait(false);
                }
            }
        }
    }

    private static async Task DeclareCaptureQueueAsync(
        IChannel channel,
        string exchange,
        string queue,
        CancellationToken cancellationToken)
    {
        await channel.ExchangeDeclareAsync(
            exchange,
            ExchangeType.Fanout,
            durable: true,
            autoDelete: false,
            arguments: null,
            passive: true,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        _ = await channel.QueueDeclareAsync(
            queue,
            durable: false,
            exclusive: true,
            autoDelete: true,
            arguments: null,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        await channel.QueueBindAsync(queue, exchange, exchange, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private static CapturedBrokerMessage ToCaptured(string exchange, BasicGetResult delivery)
    {
        var properties = delivery.BasicProperties;
        var messageId = Guid.TryParse(properties.MessageId, out var id)
            ? id
            : throw new InvalidOperationException("A captured broker envelope has no valid message id.");
        var headers = properties.Headers is null
            ? [with(StringComparer.Ordinal)]
            : new Dictionary<string, object?>(properties.Headers, StringComparer.Ordinal);
        return new CapturedBrokerMessage(
            exchange,
            messageId,
            properties.Type,
            properties.ContentType,
            HeaderText(headers, "tenant-id"),
            delivery.Body.ToArray(),
            headers);
    }

    private static string? HeaderText(Dictionary<string, object?> headers, string key) =>
        !headers.TryGetValue(key, out var value) || value is null
            ? null
            : value switch
            {
                byte[] bytes => Encoding.UTF8.GetString(bytes),
                string text => text,
                _ => Convert.ToString(value, CultureInfo.InvariantCulture),
            };

    private static async Task DropOutboxCaptureAsync(
        string connectionString,
        string schema,
        string table,
        string function,
        string trigger)
    {
        var connection = new NpgsqlConnection(connectionString);
        await using var connectionLifetime = connection.ConfigureAwait(false);
        await connection.OpenAsync(CancellationToken.None).ConfigureAwait(false);
        await ExecuteAsync(connection, $"DROP TRIGGER IF EXISTS {trigger} ON {schema}.wolverine_outgoing_envelopes", CancellationToken.None).ConfigureAwait(false);
        await ExecuteAsync(connection, $"DROP FUNCTION IF EXISTS {schema}.{function}()", CancellationToken.None).ConfigureAwait(false);
        await ExecuteAsync(connection, $"DROP TABLE IF EXISTS {schema}.{table}", CancellationToken.None).ConfigureAwait(false);
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql, CancellationToken cancellationToken)
    {
        var command = connection.CreateCommand();
        await using var commandLifetime = command.ConfigureAwait(false);
#pragma warning disable CA2100 // Every statement is a constant or a generated fixture identifier with no external input.
        command.CommandText = sql;
#pragma warning restore CA2100
        _ = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task InstallOutboxCaptureAsync(string schema, CancellationToken cancellationToken)
    {
        var orders = string.Equals(schema, OrdersSchema, StringComparison.Ordinal);
        var connectionString = orders ? _ordersConnection : _licensingConnection;
        var table = CaptureTable;
        var function = CaptureFunction;
        var trigger = CaptureTrigger;
        var connection = new NpgsqlConnection(connectionString);
        await using var connectionLifetime = connection.ConfigureAwait(false);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await ExecuteAsync(
            connection,
            $"CREATE TABLE {schema}.{table} (id uuid PRIMARY KEY, message_type text NOT NULL, body bytea NOT NULL, captured_at timestamp with time zone NOT NULL DEFAULT clock_timestamp())",
            cancellationToken).ConfigureAwait(false);
        var functionSql = string.Join(
            '\n',
            $"CREATE FUNCTION {schema}.{function}() RETURNS trigger",
            "LANGUAGE plpgsql",
            "AS $capture$",
            "BEGIN",
            $"    INSERT INTO {schema}.{table} (id, message_type, body)",
            "    VALUES (NEW.id, NEW.message_type, NEW.body)",
            "    ON CONFLICT (id) DO NOTHING;",
            "    RETURN NEW;",
            "END;",
            "$capture$");
        await ExecuteAsync(connection, functionSql, cancellationToken).ConfigureAwait(false);
        await ExecuteAsync(
            connection,
            $"CREATE TRIGGER {trigger} AFTER INSERT ON {schema}.wolverine_outgoing_envelopes FOR EACH ROW EXECUTE FUNCTION {schema}.{function}()",
            cancellationToken).ConfigureAwait(false);
    }

    private async Task PublishAsync(
        string exchange,
        Guid envelopeId,
        string messageType,
        string contentType,
        byte[] body,
        Dictionary<string, object?> headers,
        CancellationToken cancellationToken)
    {
        var properties = new BasicProperties
        {
            MessageId = envelopeId.ToString("D"),
            Type = messageType,
            ContentType = contentType,
            Persistent = true,
            Headers = new Dictionary<string, object?>(headers, StringComparer.Ordinal),
        };
        await _channel.BasicPublishAsync(exchange, exchange, mandatory: true, properties, body, cancellationToken).ConfigureAwait(false);
    }
}
