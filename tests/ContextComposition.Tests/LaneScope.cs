using Microsoft.EntityFrameworkCore;

namespace Gloaming.ContextCompositionTests;

// One operation scope of the lane context: an ordinary context on the connection string the
// consumer binds, with nothing installed by Gloaming.
internal sealed class LaneScope : IAsyncDisposable
{
    internal LaneScope(string connection) =>
        Database = new(new DbContextOptionsBuilder<DispatchLane>().UseNpgsql(connection).Options);

    internal DispatchLane Database { get; }

    public ValueTask DisposeAsync() => Database.DisposeAsync();
}
