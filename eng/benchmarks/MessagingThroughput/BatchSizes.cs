using System.Diagnostics.Metrics;

namespace MessagingThroughput;

// How many messages the batches of a run held, from the histogram that the dispatcher records. A
// dispatcher that finds fewer messages than its batch size claims a smaller batch.
internal sealed class BatchSizes : IDisposable
{
    private readonly MeterListener _listener = new();
    private long _batches,
        _messages;

    public BatchSizes()
    {
        _listener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Name == "gloaming.messaging.batch.size")
                listener.EnableMeasurementEvents(instrument);
        };
        _listener.SetMeasurementEventCallback<int>(
            (_, size, _, _) =>
            {
                Interlocked.Increment(ref _batches);
                Interlocked.Add(ref _messages, size);
            }
        );
        _listener.Start();
    }

    public void AddTo(Dictionary<string, object> result)
    {
        if (_batches == 0)
            return;

        result["dispatchBatches"] = _batches;
        result["meanBatch"] = Math.Round(_messages / (double)_batches, 1);
    }

    public void Dispose() => _listener.Dispose();
}
