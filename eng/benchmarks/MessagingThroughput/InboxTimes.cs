using System.Collections.Concurrent;
using System.Data.Common;

namespace MessagingThroughput;

// When a delivery left the broker and when its processing step committed.
internal sealed class InboxTimes
{
    public readonly ConcurrentDictionary<Guid, long> Delivered = new(8, 200_000);
    public readonly ConcurrentQueue<(Guid Id, long At)> Completed = new();
    public int Processed;
    public int HandlerCalls;
    public readonly ConcurrentDictionary<Guid, byte> Committed = new(8, 200_000);
    public int CommittedTwice;
    public long Attempts;

    // What the handler has handled in each open transaction. In a step of several deliveries each
    // has a handler from a scope of its own, and one commit covers them all.
    public readonly ConcurrentDictionary<DbTransaction, List<Guid>> Handled = new();
}
