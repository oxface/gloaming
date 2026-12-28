using System.Buffers.Binary;
using System.Data.Common;
using System.Net;
using System.Net.Sockets;
using Gloaming.Messaging.RabbitMQ;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;

namespace Gloaming.Messaging.Envelope.Tests;

// What a caller who cancelled receives from the session's own calls to the client. The client
// reports tokens that it linked to its timeouts, and an open also what the factory's socket threw.
// The sockets and the peer are the test's own, so no broker is needed.
public sealed class RabbitMqSessionCancellationTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Open_EndingWithAnotherTokenAfterCancellation_ThrowsTheCallersCancellation()
    {
        using var caller = new CancellationTokenSource();
        var failure = new OperationCanceledException(new CancellationToken(canceled: true));

        var cancelled = Assert.IsType<OperationCanceledException>(
            await FailedOpenAsync(caller, failure)
        );

        Assert.Equal(caller.Token, cancelled.CancellationToken);
        Assert.Same(failure, cancelled.InnerException);
    }

    // A session does no database work, so a DbException of the consumer's socket counts as little
    // as any other failure. The client puts its own exceptions around it.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Open_FailingInTheCallersSocketAfterCancellation_ThrowsTheClientsFailure(
        bool statement
    )
    {
        using var caller = new CancellationTokenSource();
        Exception failure = statement
            ? new CancelledStatement()
            : new IOException("refused by the consumer");

        var thrown = Assert.IsType<BrokerUnreachableException>(
            await FailedOpenAsync(caller, failure)
        );

        Assert.Same(failure, thrown.GetBaseException());
    }

    // The socket waits on the token that it gets, as the client's own does while it connects.
    [Fact]
    public async Task Open_CancelledWhileItConnects_ThrowsTheCallersCancellation()
    {
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var socket = new WaitingSocket();

        var opening = RabbitMqSession.OpenAsync(
            new() { HostName = "127.0.0.1", SocketFactory = _ => socket },
            TimeSpan.FromSeconds(1),
            cancellationToken: caller.Token
        );
        await socket.Connecting.WaitAsync(Bound, Token);
        await caller.CancelAsync();

        AssertTheClientsOwnToken(
            await Record.ExceptionAsync(() => opening.WaitAsync(Bound, Token)),
            caller.Token
        );
    }

    [Fact]
    public async Task ChannelCreation_CancelledWhileTheBrokerIsSilent_ThrowsTheCallersCancellation()
    {
        using var broker = new SilentBroker();
        await using var session = await RabbitMqSession.OpenAsync(
            new()
            {
                HostName = "127.0.0.1",
                Port = broker.Port,
                AutomaticRecoveryEnabled = false,
                // The client also waits this long for the broker to close the refused channel.
                ContinuationTimeout = TimeSpan.FromSeconds(2),
            },
            TimeSpan.FromSeconds(1),
            cancellationToken: Token
        );
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);

        var creation = session.CreateChannelAsync(cancellationToken: caller.Token);
        await broker.Silent.WaitAsync(Bound, Token);
        await caller.CancelAsync();

        AssertTheClientsOwnToken(
            await Record.ExceptionAsync(() => creation.WaitAsync(Bound, Token)),
            caller.Token
        );
    }

    // The client's exception is inside, with the token that only the client had.
    private static void AssertTheClientsOwnToken(Exception? thrown, CancellationToken caller)
    {
        var cancelled = Assert.IsType<OperationCanceledException>(thrown);
        Assert.Equal(caller, cancelled.CancellationToken);
        var reported = Assert.IsAssignableFrom<OperationCanceledException>(
            cancelled.InnerException
        );
        Assert.True(reported.CancellationToken.IsCancellationRequested);
        Assert.NotEqual(caller, reported.CancellationToken);
    }

    private static ValueTask<Exception?> FailedOpenAsync(
        CancellationTokenSource caller,
        Exception failure
    ) =>
        Record.ExceptionAsync(() =>
            RabbitMqSession.OpenAsync(
                new()
                {
                    HostName = "127.0.0.1",
                    SocketFactory = _ => new FailingSocket(caller, failure),
                },
                TimeSpan.FromSeconds(1),
                cancellationToken: caller.Token
            )
        );

    private sealed class CancelledStatement() : DbException("Operation cancelled by user.");

    private sealed class FailingSocket(CancellationTokenSource caller, Exception failure)
        : UnconnectedSocket
    {
        public override async Task ConnectAsync(
            IPAddress host,
            int port,
            CancellationToken cancellationToken = default
        )
        {
            await caller.CancelAsync();
            throw failure;
        }
    }

    private sealed class WaitingSocket : UnconnectedSocket
    {
        private readonly TaskCompletionSource _connecting = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        public Task Connecting => _connecting.Task;

        public override Task ConnectAsync(
            IPAddress host,
            int port,
            CancellationToken cancellationToken = default
        )
        {
            _connecting.TrySetResult();
            return Task.Delay(Timeout.Infinite, cancellationToken);
        }
    }

    private abstract class UnconnectedSocket : ITcpClient
    {
        public bool Connected => false;

        public TimeSpan ReceiveTimeout { get; set; }

        public Socket Client => throw new NotSupportedException();

        public abstract Task ConnectAsync(
            IPAddress host,
            int port,
            CancellationToken cancellationToken = default
        );

        public NetworkStream GetStream() => throw new NotSupportedException();

        public void Close() { }

        public void Dispose() { }
    }

    // Speaks AMQP until the connection is open and answers nothing after that.
    private sealed class SilentBroker : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly TaskCompletionSource _silent = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        public SilentBroker()
        {
            _listener.Start();
            _ = ServeAsync();
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        // Completes with the first request that gets no answer.
        public Task Silent => _silent.Task;

        public void Dispose() => _listener.Dispose();

        private async Task ServeAsync()
        {
            try
            {
                using var client = await _listener.AcceptTcpClientAsync(Token);
                var stream = client.GetStream();
                await stream.ReadExactlyAsync(new byte[8], Token);
                await OpenAsync(stream);
                _silent.SetResult();
                while (true)
                    await ReadFrameAsync(stream);
            }
            catch (Exception ended)
            {
                // Once the broker is silent, the client ends the connection here.
                _silent.TrySetException(ended);
            }
        }

        // Up to the request for a channel.
        private static async Task OpenAsync(NetworkStream stream)
        {
            // connection.start 0-9 without properties, then connection.tune and open-ok.
            await SendAsync(
                stream,
                [
                    .. (byte[])[0, 10, 0, 10, 0, 9, 0, 0, 0, 0],
                    .. (byte[])[0, 0, 0, 5],
                    .. "PLAIN"u8,
                    .. (byte[])[0, 0, 0, 5],
                    .. "en_US"u8,
                ]
            );
            await ReadFrameAsync(stream);
            await SendAsync(stream, [0, 10, 0, 30, 0, 0, 0, 2, 0, 0, 0, 0]);
            await ReadFrameAsync(stream);
            await ReadFrameAsync(stream);
            await SendAsync(stream, [0, 10, 0, 41, 0]);
            await ReadFrameAsync(stream);
        }

        // One method frame on channel zero.
        private static async Task SendAsync(NetworkStream stream, byte[] method) =>
            await stream.WriteAsync(
                (byte[])[1, 0, 0, 0, 0, 0, (byte)method.Length, .. method, 0xCE],
                Token
            );

        private static async Task ReadFrameAsync(NetworkStream stream)
        {
            var header = new byte[7];
            await stream.ReadExactlyAsync(header, Token);
            int length = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(3));
            await stream.ReadExactlyAsync(new byte[length + 1], Token);
        }
    }
}
