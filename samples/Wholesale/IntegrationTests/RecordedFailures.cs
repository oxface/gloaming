using Gloaming.Messaging;
using Gloaming.Messaging.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Gloaming.Samples.Wholesale.IntegrationTests;

// A recorded inbox or outbox failure is a result, not an exception; the operation logs the
// failure once. This provider captures the logged exception for the operation awaited on the
// current async flow, so a proof can still name the fault, even while operations race.
internal sealed class RecordedFailures : ILoggerProvider
{
    private static readonly AsyncLocal<List<Exception>?> Current = new();

    internal static void Install(IServiceCollection services) =>
        services.AddLogging(logging => logging.AddProvider(new RecordedFailures()));

    // Asserts that the operation recorded a failure and returns the exception it logged.
    internal static async Task<Exception> OfAsync(Func<Task<InboxProcessingResult>> operation)
    {
        var failures = Current.Value = [];
        Assert.Equal(InboxProcessingResult.FailureRecorded, await operation());
        return Assert.Single(failures);
    }

    internal static async Task<Exception> OfAsync(Func<Task<OutboxDispatchResult>> operation)
    {
        var failures = Current.Value = [];
        Assert.Equal(OutboxDispatchResult.FailureRecorded, await operation());
        return Assert.Single(failures);
    }

    // Returns null when the delivery was processed, or the failure the attempt recorded.
    internal static async Task<Exception?> OrNullAsync(Func<Task<InboxProcessingResult>> operation)
    {
        var failures = Current.Value = [];
        if (await operation() is var result && result == InboxProcessingResult.Processed)
        {
            Assert.Empty(failures);
            return null;
        }

        Assert.Equal(InboxProcessingResult.FailureRecorded, result);
        return Assert.Single(failures);
    }

    public ILogger CreateLogger(string categoryName) =>
        categoryName.StartsWith("Gloaming.Messaging.", StringComparison.Ordinal)
            ? new Recorder()
            : Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;

    public void Dispose() { }

    private sealed class Recorder : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Error;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        )
        {
            if (
                logLevel >= LogLevel.Error
                && exception is not null
                && Current.Value is { } failures
            )
                lock (failures)
                    failures.Add(exception);
        }
    }
}
