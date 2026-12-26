using Microsoft.Extensions.Logging;

namespace Gloaming.Messaging.WorkflowDeploymentProof;

// Keeps the type name of the latest failure Gloaming messaging logged, never its message.
internal sealed class RecordedFailureTypes : ILoggerProvider
{
    internal string? Last { get; private set; }

    public ILogger CreateLogger(string categoryName) => new Recorder(this, categoryName);

    public void Dispose() { }

    private sealed class Recorder(RecordedFailureTypes types, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) =>
            logLevel >= LogLevel.Error
            && category.StartsWith("Gloaming.Messaging.", StringComparison.Ordinal);

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        )
        {
            if (IsEnabled(logLevel) && exception is not null)
                types.Last = exception.GetType().Name;
        }
    }
}
