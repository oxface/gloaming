using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Gloaming.Messaging.TestSupport;

// A TCP proxy in front of PostgreSQL that forwards the chosen COMMIT of each connection, lets the
// server commit it, then drops the server's response and closes the connection, so the client sees
// a lost response after an actual commit. Code that begins its transactions with ADO.NET bypasses
// EF's transaction interceptors, so a lost response is injected on the wire instead. Connect
// through ConnectionString, which disables TLS and GSS encryption and pooling.
public sealed class LostCommitProxy : IAsyncDisposable
{
    private const int ProtocolVersion3 = 196608;
    private static readonly byte[] Commit = Encoding.ASCII.GetBytes("COMMIT\0");
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stopping = new();
    private readonly string _serverHost;
    private readonly int _serverPort;
    private readonly int _commitNumber;
    private readonly Task _accepting;
    private int _dropped;

    private LostCommitProxy(string connection, int commitNumber)
    {
        var builder = new System.Data.Common.DbConnectionStringBuilder
        {
            ConnectionString = connection,
        };
        _serverHost = (string)builder["Host"];
        _serverPort = builder.TryGetValue("Port", out var port)
            ? Convert.ToInt32(port, System.Globalization.CultureInfo.InvariantCulture)
            : 5432;
        _commitNumber = commitNumber;
        _listener.Start();
        builder["Host"] = "127.0.0.1";
        builder["Port"] = ((IPEndPoint)_listener.LocalEndpoint).Port;
        builder["SSL Mode"] = "Disable";
        builder["Pooling"] = false;
        ConnectionString = builder.ConnectionString;
        _accepting = AcceptAsync();
    }

    public string ConnectionString { get; }

    public int Dropped => Volatile.Read(ref _dropped);

    // Drops the response to the COMMIT with the given number, counted from one on each connection.
    public static LostCommitProxy Start(string connection, int commitNumber) =>
        new(connection, commitNumber);

    public async ValueTask DisposeAsync()
    {
        await _stopping.CancelAsync();
        _listener.Stop();
        try
        {
            await _accepting;
        }
        catch (Exception exception)
            when (exception is OperationCanceledException or SocketException) { }

        _stopping.Dispose();
    }

    private async Task AcceptAsync()
    {
        while (!_stopping.IsCancellationRequested)
        {
            var client = await _listener.AcceptTcpClientAsync(_stopping.Token);
            _ = Task.Run(() => RelayAsync(client));
        }
    }

    private async Task RelayAsync(TcpClient client)
    {
        using var server = new TcpClient();
        using (client)
        {
            try
            {
                await server.ConnectAsync(_serverHost, _serverPort, _stopping.Token);
                var lost = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously
                );
                var upstream = FrontendAsync(client.GetStream(), server.GetStream(), lost);
                var downstream = BackendAsync(server.GetStream(), client.GetStream(), lost.Task);
                await Task.WhenAny(upstream, downstream);
            }
            catch (Exception exception)
                when (exception is IOException or SocketException or OperationCanceledException) { }
        }
    }

    // Client to server: untyped requests until the startup message, then typed messages.
    private async Task FrontendAsync(Stream from, Stream to, TaskCompletionSource lost)
    {
        bool started = false;
        int commits = 0;
        var header = new byte[5];
        while (true)
        {
            int prefix = started ? 5 : 4;
            await from.ReadExactlyAsync(header.AsMemory(0, prefix), _stopping.Token);
            int length = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(started ? 1 : 0, 4));
            var body = new byte[length - 4];
            await from.ReadExactlyAsync(body, _stopping.Token);
            // Mark the chosen COMMIT before forwarding it, so its response can never pass.
            if (
                started
                && header[0] == (byte)'Q'
                && body.AsSpan().SequenceEqual(Commit)
                && ++commits == _commitNumber
            )
                lost.TrySetResult();

            await to.WriteAsync(header.AsMemory(0, prefix), _stopping.Token);
            await to.WriteAsync(body, _stopping.Token);
            await to.FlushAsync(_stopping.Token);
            if (!started)
                started = BinaryPrimitives.ReadInt32BigEndian(body) == ProtocolVersion3;
        }
    }

    // Server to client: once the chosen COMMIT is forwarded, its response is read and dropped,
    // and the relay ends, which closes both sockets.
    private async Task BackendAsync(Stream from, Stream to, Task lost)
    {
        var buffer = new byte[16 * 1024];
        while (true)
        {
            int read = await from.ReadAsync(buffer, _stopping.Token);
            if (read == 0)
                return;

            if (lost.IsCompleted)
            {
                Interlocked.Increment(ref _dropped);
                return;
            }

            await to.WriteAsync(buffer.AsMemory(0, read), _stopping.Token);
            await to.FlushAsync(_stopping.Token);
        }
    }
}
