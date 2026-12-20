using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Gloaming.Messaging.TestSupport;

// Records every native log entry so proofs can count what a worker reports for one message.
public sealed class RecordingLogs : ILoggerFactory
{
    public ConcurrentQueue<LogEntry> Entries { get; } = new();

    // Replaces any earlier logger registration, including NullLogger<>, with this recorder.
    public void Install(IServiceCollection services)
    {
        services.RemoveAll(typeof(ILogger<>));
        services.RemoveAll<ILoggerFactory>();
        services.AddSingleton<ILoggerFactory>(this);
        services.AddSingleton(typeof(ILogger<>), typeof(Logger<>));
    }

    // Gloaming entries at Warning or above. EF's own diagnostics (for example a transaction
    // cancelled by worker shutdown) are not reports about the message.
    public LogEntry[] Alerts() =>
        [
            .. Entries.Where(entry =>
                entry.Level >= LogLevel.Warning
                && entry.Category.StartsWith("Gloaming.", StringComparison.Ordinal)
            ),
        ];

    // The critical entries so far, such as a worker's reports of unconfirmed outcomes.
    public LogEntry[] Critical() => [.. Entries.Where(entry => entry.Level == LogLevel.Critical)];

    // Waits up to ten seconds until at least count critical entries were logged, and returns them.
    public async Task<LogEntry[]> CriticalAsync(int count, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        while (Critical().Length < count)
            await Task.Delay(10, timeout.Token);

        return Critical();
    }

    public ILogger CreateLogger(string categoryName) => new Recorder(this, categoryName);

    public void AddProvider(ILoggerProvider provider) { }

    public void Dispose() { }

    private sealed class Recorder(RecordingLogs logs, string category) : ILogger
    {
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
            var values = state as IEnumerable<KeyValuePair<string, object?>> ?? [];
            logs.Entries.Enqueue(
                new(
                    category,
                    logLevel,
                    formatter(state, exception),
                    values.ToDictionary(pair => pair.Key, pair => pair.Value),
                    exception
                )
            );
        }
    }
}

public sealed record LogEntry(
    string Category,
    LogLevel Level,
    string Message,
    IReadOnlyDictionary<string, object?> Values,
    Exception? Exception
)
{
    // When the entry was logged, for measuring the delay between two attempts.
    public long Timestamp { get; } = Stopwatch.GetTimestamp();

    public bool Names(Guid messageId) =>
        Values.TryGetValue("MessageId", out var value) && Equals(value, messageId);
}
