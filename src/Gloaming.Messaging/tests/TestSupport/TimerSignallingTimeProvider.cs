using System.Threading.Channels;
using Microsoft.Extensions.Time.Testing;

namespace Gloaming.Messaging.TestSupport;

// A clock that stands still until the test advances it, and reports each timer started on it. A test
// waits for the timer first: advancing earlier would leave the delay waiting.
public sealed class TimerSignallingTimeProvider : FakeTimeProvider
{
    private readonly Channel<TimeSpan> _started = Channel.CreateUnbounded<TimeSpan>();

    // The next started timer whose due time is one of the given ones. Others are passed over, such
    // as a dispatcher's publication deadline beside its worker's delays.
    public async Task<TimeSpan> TimerStartedAsync(
        IReadOnlyCollection<TimeSpan> dueTimes,
        CancellationToken cancellationToken
    )
    {
        while (true)
        {
            var dueTime = await _started.Reader.ReadAsync(cancellationToken);
            if (dueTimes.Contains(dueTime))
                return dueTime;
        }
    }

    public override ITimer CreateTimer(
        TimerCallback callback,
        object? state,
        TimeSpan dueTime,
        TimeSpan period
    )
    {
        var timer = base.CreateTimer(callback, state, dueTime, period);
        _started.Writer.TryWrite(dueTime);
        return timer;
    }
}
