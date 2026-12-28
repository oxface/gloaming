using System.Runtime.ExceptionServices;
using global::RabbitMQ.Client;
using global::RabbitMQ.Client.Events;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gloaming.Messaging.RabbitMQ;

/// <summary>Owns a RabbitMQ connection and the channels created through it.</summary>
public sealed partial class RabbitMqSession : IAsyncDisposable
{
    // The longest delay that a .NET timer accepts.
    private const uint MaxTimerDelayMilliseconds = uint.MaxValue - 1;

    private readonly Lock _gate = new();

    // Only WaitAsync is used; no wait handle is allocated. Keep it alive for admitted waiters.
    private readonly SemaphoreSlim _acquisition = new(1, 1);
    private readonly IConnection _connection;
    private readonly TimeSpan _connectionCloseTimeout;
    private readonly ILogger _logger;
    private readonly bool _automaticRecovery;
    private readonly List<IChannel> _channels = [];

    // Completes with the first terminal shutdown, off the client's callback thread; disposal
    // cancels it.
    private readonly TaskCompletionSource<ShutdownEventArgs> _terminal = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );
    private Task? _disposal;
    private bool _disposing;
    private bool _detached;

    private RabbitMqSession(
        IConnection connection,
        TimeSpan connectionCloseTimeout,
        ILogger? logger,
        bool automaticRecovery
    )
    {
        (_connection, _connectionCloseTimeout, _logger, _automaticRecovery) = (
            connection,
            connectionCloseTimeout,
            logger ?? NullLogger.Instance,
            automaticRecovery
        );
        if (!automaticRecovery)
        {
            connection.ConnectionShutdownAsync += OnShutdownAsync;
            connection.ConnectionBlockedAsync += OnBlockedAsync;
            connection.ConnectionUnblockedAsync += OnUnblockedAsync;
        }
    }

    /// <summary>Opens a connection from the caller's connection factory, which the session never
    /// changes.</summary>
    /// <remarks>
    /// The factory's <see cref="ConnectionFactory.ContinuationTimeout"/> also bounds the internal
    /// channel-zero close continuation during disposal. A factory with
    /// <see cref="ConnectionFactory.AutomaticRecoveryEnabled"/> turned off opens a nonrecovering
    /// session, which observes terminal shutdown.
    /// </remarks>
    /// <param name="factory">The connection factory, configured by the caller.</param>
    /// <param name="connectionCloseTimeout">How long disposal lets the connection close before the
    /// client aborts it. The client applies its own minimum.</param>
    /// <param name="logger">Records terminal loss and blocked and unblocked notifications of a
    /// nonrecovering session, or <see langword="null"/>.</param>
    /// <param name="cancellationToken">Cancels opening the connection.</param>
    /// <returns>The open session.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="connectionCloseTimeout"/> is
    /// zero or negative, or longer than <c>uint.MaxValue - 1</c> milliseconds.</exception>
    /// <exception cref="global::RabbitMQ.Client.Exceptions.BrokerUnreachableException">The client
    /// could not open a connection.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled before the connection
    /// opened, and the client reported that. When it named another token, its exception is the
    /// inner one.</exception>
    public static async Task<RabbitMqSession> OpenAsync(
        ConnectionFactory factory,
        TimeSpan connectionCloseTimeout,
        ILogger? logger = null,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(factory);
        // The client's abort uses .NET timers: reject infinite and unsupported windows.
        if (
            connectionCloseTimeout <= TimeSpan.Zero
            || connectionCloseTimeout.TotalMilliseconds > MaxTimerDelayMilliseconds
        )
            throw new ArgumentOutOfRangeException(
                nameof(connectionCloseTimeout),
                "Use a positive finite native timer window."
            );

        bool automaticRecovery = factory.AutomaticRecoveryEnabled;
        return new(
            await CallClientAsync(factory.CreateConnectionAsync, cancellationToken),
            connectionCloseTimeout,
            logger,
            automaticRecovery
        );
    }

    /// <summary>The session's connection, for client features that the session does not
    /// wrap.</summary>
    /// <remarks>
    /// The session owns the connection: on a nonrecovering session, closing or disposing it is
    /// session loss. A channel created directly on it belongs to the caller, who disposes it. The
    /// session does not observe such a channel, so closing it, or the broker closing it, is not
    /// session loss. Disposing the session closes the connection and every channel on it. Do not
    /// dispose the session from an event handler of the client: the close then waits for a timeout.
    /// Dispose it outside the handler, on a nonrecovering session after
    /// <see cref="WaitForTerminalShutdownAsync"/>.
    /// </remarks>
    public IConnection Connection => _connection;

    /// <summary>Creates a channel that the session owns and disposes.</summary>
    /// <remarks>
    /// The caller publishes and consumes on the channel with the client's own API. The session
    /// keeps the channel until its own disposal, and on a nonrecovering session closing it is
    /// session loss. Create a short-lived channel on <see cref="Connection"/> instead.
    /// </remarks>
    /// <param name="options">The client's channel options, or <see langword="null"/> for its
    /// defaults.</param>
    /// <param name="cancellationToken">Cancels creating the channel.</param>
    /// <returns>The open channel.</returns>
    /// <exception cref="ObjectDisposedException">The session is disposed.</exception>
    /// <exception cref="global::RabbitMQ.Client.Exceptions.AlreadyClosedException">The connection
    /// is closed and the session is not disposed.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled before the channel was
    /// created. The client's cancellation with another token, if there was one, is the inner
    /// exception.</exception>
    public async Task<IChannel> CreateChannelAsync(
        CreateChannelOptions? options = null,
        CancellationToken cancellationToken = default
    )
    {
        lock (_gate)
            ObjectDisposedException.ThrowIf(_disposing, this);

        await _acquisition.WaitAsync(cancellationToken);
        try
        {
            lock (_gate)
                ObjectDisposedException.ThrowIf(_disposing, this);

            var channel = await CallClientAsync(
                token => _connection.CreateChannelAsync(options, token),
                cancellationToken
            );
            bool observe;
            lock (_gate)
            {
                _channels.Add(channel);
                observe = !_automaticRecovery && !_detached;
            }

            if (observe)
            {
                // A handler added late can run at once: never subscribe under the gate.
                channel.ChannelShutdownAsync += OnShutdownAsync;
                lock (_gate)
                    observe = !_detached;

                if (!observe)
                    channel.ChannelShutdownAsync -= OnShutdownAsync;
            }

            return channel;
        }
        finally
        {
            _acquisition.Release();
        }
    }

    /// <summary>Waits for the first unexpected terminal shutdown of a nonrecovering session: the
    /// loss of its connection or of any owned channel.</summary>
    /// <remarks>
    /// A shutdown that happened before the call completes the wait at once. Cancelling
    /// <paramref name="cancellationToken"/> is the intentional stop: the wait ends cancelled unless
    /// a shutdown already completed it, and a token already cancelled at the call ends it cancelled
    /// even after a shutdown. Disposing the session also ends every pending wait cancelled. The
    /// wait does not complete on the thread that runs the client's shutdown event.
    /// </remarks>
    /// <param name="cancellationToken">Signals the intentional stop.</param>
    /// <returns>The shutdown reason that the client reported.</returns>
    /// <exception cref="InvalidOperationException">The session recovers automatically.</exception>
    /// <exception cref="ObjectDisposedException">The session is disposed.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled, or the session was
    /// disposed, before a shutdown completed the wait.</exception>
    public Task<ShutdownEventArgs> WaitForTerminalShutdownAsync(
        CancellationToken cancellationToken = default
    )
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposing, this);
            if (_automaticRecovery)
                throw new InvalidOperationException(
                    "Disable native automatic recovery before observing terminal shutdown."
                );
        }

        return cancellationToken.IsCancellationRequested
            ? Task.FromCanceled<ShutdownEventArgs>(cancellationToken)
            : _terminal.Task.WaitAsync(cancellationToken);
    }

    /// <summary>Aborts the connection, then disposes the channels and the connection.</summary>
    /// <remarks>Every step runs even when an earlier one fails. A later call returns the same
    /// disposal. A single failure is rethrown as it is.</remarks>
    /// <returns>A task that completes when the connection and the channels are released.</returns>
    /// <exception cref="AggregateException">More than one step failed.</exception>
    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            _disposing = true;
            DetachNativeHandlersLocked();
            _terminal.TrySetCanceled();
            return new(_disposal ??= DisposeCoreAsync());
        }
    }

    // The client links the caller's token to its own timeouts and reports the linked token. Its
    // other exceptions, and those of the caller's own socket or credentials provider, keep their
    // type.
    private static async Task<T> CallClientAsync<T>(
        Func<CancellationToken, Task<T>> call,
        CancellationToken cancellationToken
    )
    {
        try
        {
            return await call(cancellationToken);
        }
        catch (OperationCanceledException failure)
            when (cancellationToken.IsCancellationRequested
                && failure.CancellationToken != cancellationToken
            )
        {
            throw new OperationCanceledException(
                "The caller cancelled the operation.",
                failure,
                cancellationToken
            );
        }
    }

    private Task OnShutdownAsync(object sender, ShutdownEventArgs reason)
    {
        bool first;
        lock (_gate)
        {
            if (_disposing)
                return Task.CompletedTask;

            // Waiters continue asynchronously, so completing under the gate runs no user code.
            first = _terminal.TrySetResult(reason);
        }

        if (first)
            BrokerLost(_logger, reason.Initiator, reason.ReplyCode);

        return Task.CompletedTask;
    }

    private Task OnBlockedAsync(object sender, ConnectionBlockedEventArgs reason)
    {
        if (Diagnosing())
            BrokerBlocked(_logger, reason.Reason);

        return Task.CompletedTask;
    }

    private Task OnUnblockedAsync(object sender, AsyncEventArgs args)
    {
        if (Diagnosing())
            BrokerUnblocked(_logger);

        return Task.CompletedTask;
    }

    private bool Diagnosing()
    {
        lock (_gate)
            return !_disposing;
    }

    private void DetachNativeHandlersLocked()
    {
        if (_detached || _automaticRecovery)
            return;

        _detached = true;
        _connection.ConnectionShutdownAsync -= OnShutdownAsync;
        _connection.ConnectionBlockedAsync -= OnBlockedAsync;
        _connection.ConnectionUnblockedAsync -= OnUnblockedAsync;
        foreach (var channel in _channels)
            channel.ChannelShutdownAsync -= OnShutdownAsync;
    }

    private async Task DisposeCoreAsync()
    {
        // DisposeAsync admits cleanup under gate; the client's callbacks must run outside it.
        await Task.Yield();
        await _acquisition.WaitAsync();
        try
        {
            await DisposeResourcesAsync();
        }
        finally
        {
            _acquisition.Release();
        }
    }

    private async Task DisposeResourcesAsync()
    {
        List<Exception> failures = [];
        try
        {
            await _connection.AbortAsync(_connectionCloseTimeout);
        }
        catch (Exception failure)
        {
            failures.Add(failure);
        }

        for (int index = _channels.Count - 1; index >= 0; index--)
        {
            try
            {
                await _channels[index].DisposeAsync();
            }
            catch (Exception failure)
            {
                failures.Add(failure);
            }
        }

        try
        {
            await _connection.DisposeAsync();
        }
        catch (Exception failure)
        {
            failures.Add(failure);
        }

        if (failures.Count == 1)
            ExceptionDispatchInfo.Capture(failures[0]).Throw();

        if (failures.Count > 1)
            throw new AggregateException(failures);
    }

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "Broker session lost ({Initiator}, code {ReplyCode}). Consumer stop/restart policy applies."
    )]
    private static partial void BrokerLost(
        ILogger logger,
        ShutdownInitiator initiator,
        ushort replyCode
    );

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Broker connection blocked: {Reason}. Publication acceptance remains unknown."
    )]
    private static partial void BrokerBlocked(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "Broker connection unblocked.")]
    private static partial void BrokerUnblocked(ILogger logger);
}
