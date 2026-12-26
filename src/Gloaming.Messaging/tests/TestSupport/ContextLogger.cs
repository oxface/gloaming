using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Gloaming.Messaging.TestSupport;

public sealed class ContextLogger<T> : ILogger<T>
{
    public ConcurrentQueue<(ActivityContext Context, Exception? Failure)> Errors { get; } = new();

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter
    )
    {
        if (logLevel == LogLevel.Error)
            Errors.Enqueue((Activity.Current?.Context ?? default, exception));
    }
}
