using System.Net;
using System.Net.Sockets;

namespace Gloaming.Samples.Wholesale.IntegrationTests;

// A loopback endpoint that stands in for a database or broker a child host is configured with.
// It never accepts or answers: a connection the child opens stays in the listen queue, so a
// refusal test can show that startup stopped before that boundary, and its paired control can
// show that the same configuration reaches it.
internal sealed class ConnectionListener : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);

    internal ConnectionListener() => _listener.Start();

    private int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    internal string Postgres =>
        $"Host=127.0.0.1;Port={Port};Database=unused;Username=unused;Password=unused;Timeout=5";

    internal string Amqp => $"amqp://unused:unused@127.0.0.1:{Port}";

    // Read after the child exits: on Linux a connection it opened stays queued until accepted,
    // even after the child closes it.
    internal bool Reached => _listener.Pending();

    internal Task WaitForConnectionAsync(CancellationToken token) =>
        Wait.EventuallyAsync(
            _ => Task.FromResult(_listener.Pending()),
            TimeSpan.FromSeconds(30),
            token
        );

    public void Dispose() => _listener.Stop();
}
