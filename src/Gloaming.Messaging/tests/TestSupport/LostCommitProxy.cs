using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Gloaming.Messaging.TestSupport;

/// <summary>A TCP proxy in front of PostgreSQL that forwards the chosen <c>COMMIT</c> of each
/// connection, lets the server commit it, then drops the server's response and closes the
/// connection, so the client sees a lost response after an actual commit.</summary>
/// <remarks>Code that begins its transactions with ADO.NET bypasses EF's transaction
/// interceptors, so a lost response is injected on the wire instead. Connect through
/// <see cref="ConnectionString"/>, which disables TLS and GSS encryption and pooling.</remarks>
public sealed class LostCommitProxy : IAsyncDisposable
{
    private const int ProtocolVersion3 = 196608;
    private static readonly byte[] Commit = Encoding.ASCII.GetBytes("COMMIT\0");
    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource stopping = new();
    private readonly string serverHost;
    private readonly int serverPort;
    private readonly int commitNumber;
    private readonly Task accepting;
    private int dropped;

    private LostCommitProxy(string connection, int commitNumber)
    {
        var builder = new System.Data.Common.DbConnectionStringBuilder
        {
            ConnectionString = connection,
        };
        serverHost = (string)builder["Host"];
        serverPort = builder.TryGetValue("Port", out var port)
            ? Convert.ToInt32(port, System.Globalization.CultureInfo.InvariantCulture)
            : 5432;
        this.commitNumber = commitNumber;
        listener.Start();
        builder["Host"] = "127.0.0.1";
        builder["Port"] = ((IPEndPoint)listener.LocalEndpoint).Port;
        builder["SSL Mode"] = "Disable";
        builder["Pooling"] = false;
        ConnectionString = builder.ConnectionString;
        accepting = AcceptAsync();
    }

    /// <summary>The connection string to use through the proxy.</summary>
    public string ConnectionString { get; }

    /// <summary>How many commit responses the proxy has dropped.</summary>
    public int Dropped => Volatile.Read(ref dropped);

    /// <summary>Starts a proxy for the server in <paramref name="connection"/> that drops the
    /// response to the <paramref name="commitNumber"/>th <c>COMMIT</c> of each connection.</summary>
    /// <param name="connection">An Npgsql connection string with <c>Host</c> and <c>Port</c>.</param>
    /// <param name="commitNumber">The one-based commit whose response is lost.</param>
    public static LostCommitProxy Start(string connection, int commitNumber) =>
        new(connection, commitNumber);

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await stopping.CancelAsync();
        listener.Stop();
        try
        {
            await accepting;
        }
        catch (Exception exception)
            when (exception is OperationCanceledException or SocketException) { }

        stopping.Dispose();
    }

    private async Task AcceptAsync()
    {
        while (!stopping.IsCancellationRequested)
        {
            var client = await listener.AcceptTcpClientAsync(stopping.Token);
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
                await server.ConnectAsync(serverHost, serverPort, stopping.Token);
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
            await from.ReadExactlyAsync(header.AsMemory(0, prefix), stopping.Token);
            int length = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(started ? 1 : 0, 4));
            var body = new byte[length - 4];
            await from.ReadExactlyAsync(body, stopping.Token);
            // Mark the chosen COMMIT before forwarding it, so its response can never pass.
            if (
                started
                && header[0] == (byte)'Q'
                && body.AsSpan().SequenceEqual(Commit)
                && ++commits == commitNumber
            )
                lost.TrySetResult();

            await to.WriteAsync(header.AsMemory(0, prefix), stopping.Token);
            await to.WriteAsync(body, stopping.Token);
            await to.FlushAsync(stopping.Token);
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
            int read = await from.ReadAsync(buffer, stopping.Token);
            if (read == 0)
                return;
            if (lost.IsCompleted)
            {
                Interlocked.Increment(ref dropped);
                return;
            }

            await to.WriteAsync(buffer.AsMemory(0, read), stopping.Token);
            await to.FlushAsync(stopping.Token);
        }
    }
}
