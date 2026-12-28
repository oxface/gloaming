using Microsoft.Extensions.Logging;

namespace MessagingThroughput;

// Keeps what the workers log at Warning or above, so that an error inside a run is reported with
// it.
internal sealed class LogCollector : ILoggerProvider, ILogger
{
    private readonly Dictionary<string, int> _counts = [];
    private readonly List<string> _first = [];

    public ILogger CreateLogger(string categoryName) => this;

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

    public void Log<TState>(
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter
    )
    {
        if (!IsEnabled(logLevel))
            return;

        var root = exception?.GetBaseException();
        Add(
            $"{logLevel}: {eventId.Name} {root?.GetType().Name} {root?.Message.Split('\n')[0]}",
            exception
        );
    }

    public void Add(string key, Exception? exception = null)
    {
        lock (_counts)
        {
            _counts[key] = _counts.GetValueOrDefault(key) + 1;
            if (_first.Count < 5 && exception is not null)
                _first.Add(exception.ToString());
        }
    }

    public int Total
    {
        get
        {
            lock (_counts)
                return _counts.Values.Sum();
        }
    }

    public object Summary()
    {
        lock (_counts)
            return new { counts = new Dictionary<string, int>(_counts), first = _first.ToArray() };
    }

    public void Dispose() { }
}
