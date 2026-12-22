using System.Globalization;
using System.Security.Cryptography;
using RabbitMQ.Client;
using Teck.Cloud.Commerce.Contracts;
using Testcontainers.RabbitMq;
using Xunit;

namespace Commerce.IntegrationTests.Infrastructure;

/// <summary>Disposable real RabbitMQ broker for durable commerce messaging.</summary>
public sealed class CommerceRabbitMqFixture : IAsyncLifetime
{
    private const int AmqpPort = RabbitMqBuilder.RabbitMqPort;

    private readonly string _password = RandomNumberGenerator.GetHexString(32);
    private RabbitMqContainer _container = null!;

    /// <summary>Gets the broker URI handed to every commerce host.</summary>
    public Uri Uri { get; private set; } = null!;

    internal string ContainerId => _container.Id;

    /// <inheritdoc/>
    public async ValueTask InitializeAsync()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(3));
        _container = new RabbitMqBuilder("dhi.io/rabbitmq:4.4.2@sha256:21134c1bdef2438223405f5d88ec6ee01b8bca8691d8a0ef106768fe2bd77db5")
            .WithUsername("commerce")
            .WithPassword(_password)
            .Build();
        try
        {
            await _container.StartAsync(deadline.Token).ConfigureAwait(false);
            Uri = ReadBrokerUri();

            // The first host may listen before its peer has declared the commerce topology.
            await DeclareCommerceTopologyAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (Exception failure)
        {
            await CommerceFixtureCleanup.AfterFailureAsync(failure, this).ConfigureAwait(false);
            throw;
        }
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        if (_container is not null)
        {
            var container = _container;
            _container = null!;
            await container.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Stops the broker to withhold durable delivery.</summary>
    /// <param name="cancellationToken">Operation cancellation.</param>
    /// <returns>The stop task.</returns>
    internal Task StopAsync(CancellationToken cancellationToken) => RunBrokerCommandAsync("stop_app", cancellationToken);

    /// <summary>Restarts the same broker instance for recovery.</summary>
    /// <param name="cancellationToken">Operation cancellation.</param>
    /// <returns>The restart task.</returns>
    internal async Task StartAsync(CancellationToken cancellationToken)
    {
        await RunBrokerCommandAsync("start_app", cancellationToken).ConfigureAwait(false);
        VerifyMappedPort();
        var factory = new ConnectionFactory { Uri = Uri };
        var connection = await factory.CreateConnectionAsync(cancellationToken).ConfigureAwait(false);
        await connection.DisposeAsync().ConfigureAwait(false);
    }

    private Uri ReadBrokerUri()
    {
        var mappedPort = _container.GetMappedPublicPort(AmqpPort);
        return mappedPort == 0
            ? throw new InvalidOperationException("The broker did not receive a mapped AMQP port.")
            : new Uri($"amqp://commerce:{_password}@{_container.Hostname}:{mappedPort.ToString(CultureInfo.InvariantCulture)}");
    }

    private async Task RunBrokerCommandAsync(string command, CancellationToken cancellationToken)
    {
        var result = await _container.ExecAsync(["rabbitmqctl", command], cancellationToken).ConfigureAwait(false);
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException(
                string.Create(CultureInfo.InvariantCulture, $"rabbitmqctl {command} exited with code {result.ExitCode}."));
        }
    }

    private void VerifyMappedPort()
    {
        var mappedPort = _container.GetMappedPublicPort(AmqpPort);
        if (mappedPort != Uri.Port)
        {
            throw new InvalidOperationException(
                string.Create(CultureInfo.InvariantCulture, $"The broker mapped host port {mappedPort} does not match the fixture endpoint port {Uri.Port}."));
        }
    }

    private async Task DeclareCommerceTopologyAsync(CancellationToken cancellationToken)
    {
        const string deadLetterExchange = "wolverine-dead-letter-queue";
        var factory = new ConnectionFactory { Uri = Uri };
        var connection = await factory.CreateConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var connectionLease = connection.ConfigureAwait(false);
        var channel = await connection.CreateChannelAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        await using var channelLease = channel.ConfigureAwait(false);
        var arguments = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["x-dead-letter-exchange"] = deadLetterExchange,
        };
        foreach (var name in new[] { deadLetterExchange, CommerceMessaging.LicenseDesired, CommerceMessaging.LicenseState })
        {
            await channel.ExchangeDeclareAsync(name, ExchangeType.Fanout, durable: true, cancellationToken: cancellationToken).ConfigureAwait(false);
            _ = await channel.QueueDeclareAsync(
                name,
                durable: true,
                exclusive: false,
                autoDelete: false,
                arguments: string.Equals(name, deadLetterExchange, StringComparison.Ordinal) ? null : arguments,
                cancellationToken: cancellationToken).ConfigureAwait(false);
            await channel.QueueBindAsync(name, name, name, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
    }
}
