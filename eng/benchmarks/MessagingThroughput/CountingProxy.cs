using System.Net;
using System.Net.Sockets;

namespace MessagingThroughput;

// Counts round trips without the driver's help: a round trip is one turn of the direction on the
// wire, from the server's bytes back to the client's.
internal sealed class CountingProxy : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly string _host;
    private readonly int _port;
    public int Turns;
    public long BytesOut,
        BytesIn;
    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public CountingProxy(string host, int port)
    {
        (_host, _port) = (host, port);
        _listener.Start();
        _ = AcceptAsync();
    }

    private async Task AcceptAsync()
    {
        try
        {
            while (true)
            {
                var client = await _listener.AcceptTcpClientAsync();
                var server = new TcpClient { NoDelay = true };
                client.NoDelay = true;
                await server.ConnectAsync(_host, _port);
                int last = 0;
                async Task Pump(NetworkStream from, NetworkStream to, int direction)
                {
                    var buffer = new byte[65536];
                    try
                    {
                        int read;
                        while ((read = await from.ReadAsync(buffer)) > 0)
                        {
                            if (
                                Interlocked.Exchange(ref last, direction) != direction
                                && direction == 1
                            )
                                Interlocked.Increment(ref Turns);
                            if (direction == 1)
                                Interlocked.Add(ref BytesOut, read);
                            else
                                Interlocked.Add(ref BytesIn, read);
                            await to.WriteAsync(buffer.AsMemory(0, read));
                        }
                    }
                    catch (Exception e) when (e is IOException or ObjectDisposedException) { }

                    client.Dispose();
                    server.Dispose();
                }

                _ = Pump(client.GetStream(), server.GetStream(), 1);
                _ = Pump(server.GetStream(), client.GetStream(), 2);
            }
        }
        catch (Exception e) when (e is SocketException or ObjectDisposedException) { }
    }

    public void Dispose() => _listener.Dispose();
}
