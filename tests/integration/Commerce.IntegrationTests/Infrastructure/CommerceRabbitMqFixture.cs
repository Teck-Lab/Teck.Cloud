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
    private const int AmqpPort = 5672;

    private readonly string _password = RandomNumberGenerator.GetHexString(32);
    private readonly int _hostPort = FreePort.Next();
    private RabbitMqContainer _container = null!;

    /// <summary>Gets the broker URI handed to every commerce host.</summary>
    public Uri Uri { get; private set; } = null!;

    /// <inheritdoc/>
    public async ValueTask InitializeAsync()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(3));
        _container = new RabbitMqBuilder("rabbitmq:4-alpine")
            .WithUsername("commerce")
            .WithPassword(_password)
            .WithPortBinding(_hostPort, AmqpPort)
            .Build();
        await _container.StartAsync(deadline.Token).ConfigureAwait(false);
        Uri = new Uri(string.Create(CultureInfo.InvariantCulture, $"amqp://commerce:{_password}@{_container.Hostname}:{_hostPort}"));
        VerifyMappedPort();

        // The first host may listen before its peer has declared the commerce topology.
        await DeclareCommerceTopologyAsync(deadline.Token).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        if (_container is not null)
        {
            await _container.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Stops the broker to withhold durable delivery.</summary>
    /// <param name="cancellationToken">Operation cancellation.</param>
    /// <returns>The stop task.</returns>
    internal Task StopAsync(CancellationToken cancellationToken) => _container.StopAsync(cancellationToken);

    /// <summary>Restarts the same broker instance for recovery.</summary>
    /// <param name="cancellationToken">Operation cancellation.</param>
    /// <returns>The restart task.</returns>
    internal async Task StartAsync(CancellationToken cancellationToken)
    {
        await _container.StartAsync(cancellationToken).ConfigureAwait(false);
        VerifyMappedPort();
        var factory = new ConnectionFactory { Uri = Uri };
        var connection = await factory.CreateConnectionAsync(cancellationToken).ConfigureAwait(false);
        await connection.DisposeAsync().ConfigureAwait(false);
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
