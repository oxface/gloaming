using System.Data.Common;

namespace Gloaming.EventSourcing.FeedBehaviour;

// An open connection and the timeouts of the commands that ran on it so far, in order.
public sealed class RecordedSession(
    DbConnection connection,
    Func<int[]> timeouts,
    params IDisposable[] resources
) : IAsyncDisposable
{
    public DbConnection Connection => connection;

    public int[] Timeouts => timeouts();

    public async ValueTask DisposeAsync()
    {
        await connection.DisposeAsync();
        foreach (var resource in resources)
            resource.Dispose();
    }
}
