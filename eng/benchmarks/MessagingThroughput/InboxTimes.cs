using System.Collections.Concurrent;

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
}
