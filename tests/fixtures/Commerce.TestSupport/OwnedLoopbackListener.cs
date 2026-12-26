using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Server.Kestrel.Transport.Sockets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Commerce.TestSupport;

/// <summary>Retains one stock Kestrel bind across successive application lifetimes.</summary>
internal sealed class OwnedLoopbackListener : IAsyncDisposable
{
    private readonly Socket _socket;
    private readonly IConnectionListener _transport;
    private readonly SemaphoreSlim _transition = new(1, 1);
    private CancellationTokenSource? _rejecting;
    private Task? _rejectionLoop;
    private bool _leased;
    private int _disposed;

    private OwnedLoopbackListener(Socket socket, IConnectionListener transport)
    {
        _socket = socket;
        _transport = transport;
        EndPoint = (IPEndPoint)transport.EndPoint;
        Address = new Uri(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"http://{EndPoint}"));
        StartRejecting();
    }

    internal IPEndPoint EndPoint { get; }

    internal Uri Address { get; }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await _transition.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            try
            {
                await StopRejectingAsync(CancellationToken.None).ConfigureAwait(false);
            }
            finally
            {
                await _transport.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            _transition.Dispose();
        }
    }

    internal static async Task<OwnedLoopbackListener> AllocateAsync(CancellationToken cancellationToken)
    {
        Socket? socket = null;
        IConnectionListener? transport = null;
        var options = new SocketTransportOptions
        {
            CreateBoundListenSocket = endpoint =>
            {
                socket = SocketTransportOptions.CreateDefaultBoundListenSocket(endpoint);
                socket.Blocking = false;
                return socket;
            },
        };
        var factory = new SocketTransportFactory(Options.Create(options), NullLoggerFactory.Instance);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            transport = await factory.BindAsync(new IPEndPoint(IPAddress.Loopback, 0), cancellationToken).ConfigureAwait(false);
            return new OwnedLoopbackListener(socket!, transport);
        }
        catch (Exception failure)
        {
            if (transport is null)
            {
                socket?.Dispose();
            }
            else
            {
                await CommerceFixtureCleanup.AfterFailureAsync(failure, transport).ConfigureAwait(false);
            }

            throw;
        }
    }

    internal static void Attach(IServiceCollection services, params OwnedLoopbackListener[] owners)
    {
        var endpoints = owners.ToDictionary(static owner => owner.EndPoint);
        _ = services.RemoveAll<IConnectionListenerFactory>();
        _ = services.AddSingleton<IConnectionListenerFactory>(new LeaseFactory(endpoints));
    }

    private async ValueTask<IConnectionListener> ClaimAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        if (!await _transition.WaitAsync(0, cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"A listener transition is already in progress for {EndPoint}."));
        }

        try
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            if (_leased)
            {
                throw new InvalidOperationException(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"The fixture listener {EndPoint} is already leased."));
            }

            using var handover = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            handover.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                await StopRejectingAsync(handover.Token).ConfigureAwait(false);
                DiscardPendingConnections(handover.Token);
                handover.Token.ThrowIfCancellationRequested();
                var lease = new Lease(this);
                _leased = true;
                return lease;
            }
            catch
            {
                // StopRejectingAsync has joined the old consumer, even when the handover timed out.
                StartRejecting();
                throw;
            }
        }
        finally
        {
            _ = _transition.Release();
        }
    }

    private async ValueTask ReleaseAsync()
    {
        await _transition.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            _leased = false;
            if (_disposed == 0)
            {
                StartRejecting();
            }
        }
        finally
        {
            _ = _transition.Release();
        }
    }

    private void StartRejecting()
    {
        _rejecting = new CancellationTokenSource();
        _rejectionLoop = RejectConnectionsAsync(_rejecting.Token);
    }

    private async Task StopRejectingAsync(CancellationToken cancellationToken)
    {
        if (_rejecting is not { } rejecting || _rejectionLoop is not { } loop)
        {
            return;
        }

        try
        {
            await rejecting.CancelAsync().ConfigureAwait(false);
            await loop.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            try
            {
                await loop.ConfigureAwait(false);
            }
            finally
            {
                _rejectionLoop = null;
                _rejecting?.Dispose();
                _rejecting = null;
            }
        }
    }

    private async Task RejectConnectionsAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                using var connection = await _socket.AcceptAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Handover and final teardown cancel this accept without closing the fixture socket.
        }
    }

    private void DiscardPendingConnections(CancellationToken cancellationToken)
    {
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var connection = _socket.Accept();
            }
        }
        catch (SocketException failure) when (failure.SocketErrorCode == SocketError.WouldBlock)
        {
            // This nonblocking accept found no completed pending connection. Hand over now.
        }
    }

    private sealed class LeaseFactory(IReadOnlyDictionary<IPEndPoint, OwnedLoopbackListener> endpoints) : IConnectionListenerFactory
    {
        /// <inheritdoc/>
        public ValueTask<IConnectionListener> BindAsync(EndPoint endpoint, CancellationToken cancellationToken = default) =>
            endpoint is IPEndPoint ip && endpoints.TryGetValue(ip, out var owner)
                ? owner.ClaimAsync(cancellationToken)
                : throw new InvalidOperationException($"No fixture listener owns {endpoint}.");
    }

    private sealed class Lease(OwnedLoopbackListener owner) : IConnectionListener
    {
        private readonly CancellationTokenSource _unbound = new();
        private int _disposed;

        /// <inheritdoc/>
        public EndPoint EndPoint => owner.EndPoint;

        /// <inheritdoc/>
        public async ValueTask<ConnectionContext?> AcceptAsync(CancellationToken cancellationToken = default)
        {
            using var accept = CancellationTokenSource.CreateLinkedTokenSource(_unbound.Token, cancellationToken);
            try
            {
                var connection = await owner._transport.AcceptAsync(accept.Token).ConfigureAwait(false);
                if (!accept.IsCancellationRequested || connection is null)
                {
                    return connection;
                }

                try
                {
                    connection.Abort();
                }
                finally
                {
                    await connection.DisposeAsync().ConfigureAwait(false);
                }

                return null;
            }
            catch (OperationCanceledException) when (accept.IsCancellationRequested)
            {
                return null;
            }
        }

        /// <inheritdoc/>
        public ValueTask UnbindAsync(CancellationToken cancellationToken = default) => new(_unbound.CancelAsync());

        /// <inheritdoc/>
        public async ValueTask DisposeAsync()
        {
            // Kestrel unbinds and joins its accept loop before disposing this lease.
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                _unbound.Dispose();
                await owner.ReleaseAsync().ConfigureAwait(false);
            }
        }
    }
}
