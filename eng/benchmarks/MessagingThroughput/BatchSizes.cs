using System.Diagnostics.Metrics;

namespace MessagingThroughput;

// How many messages the batches of a run held, from the histogram that the dispatcher and the inbox
// processor record, apart by operation. One that finds fewer messages than its batch size takes a
// smaller batch.
internal sealed class BatchSizes : IDisposable
{
    private readonly MeterListener _listener = new();
    private long _dispatches,
        _dispatched,
        _steps,
        _processed;

    public BatchSizes()
    {
        _listener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Name == "gloaming.messaging.batch.size")
                listener.EnableMeasurementEvents(instrument);
        };
        _listener.SetMeasurementEventCallback<int>(
            (_, size, tags, _) =>
            {
                foreach (var tag in tags)
                {
                    if (tag.Key != "messaging.operation.name")
                        continue;

                    if (tag.Value is "dispatch")
                    {
                        Interlocked.Increment(ref _dispatches);
                        Interlocked.Add(ref _dispatched, size);
                    }
                    else if (tag.Value is "process")
                    {
                        Interlocked.Increment(ref _steps);
                        Interlocked.Add(ref _processed, size);
                    }
                }
            }
        );
        _listener.Start();
    }

    public void AddTo(Dictionary<string, object> result)
    {
        if (_dispatches > 0)
        {
            result["dispatchBatches"] = _dispatches;
            result["meanBatch"] = Math.Round(_dispatched / (double)_dispatches, 1);
        }

        if (_steps > 0)
        {
            result["processBatches"] = _steps;
            result["meanProcessBatch"] = Math.Round(_processed / (double)_steps, 1);
        }
    }

    public void Dispose() => _listener.Dispose();
}
