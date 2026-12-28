using System.Collections.Concurrent;
using System.Diagnostics;

namespace MessagingThroughput;

// Counts what a run publishes, when, and whether any message is published twice.
internal sealed class Sink(int capacity)
{
    public readonly long[] At = new long[capacity];
    public readonly ConcurrentDictionary<Guid, byte> Seen = new(8, capacity);
    public int Count;
    public int Duplicates;
    public int Target = int.MaxValue;
    public readonly TaskCompletionSource Done = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );

    // Set in the scenarios that need the latency of each message.
    public ConcurrentDictionary<Guid, long>? Published;

    public void Add(Guid id)
    {
        if (!Seen.TryAdd(id, 0))
            Interlocked.Increment(ref Duplicates);
        int index = Interlocked.Increment(ref Count);
        if (index <= At.Length)
            At[index - 1] = Stopwatch.GetTimestamp();
        if (index == Target)
            Done.TrySetResult();
    }
}
