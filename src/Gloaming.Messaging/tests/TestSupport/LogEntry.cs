using Microsoft.Extensions.Logging;

namespace Gloaming.Messaging.TestSupport;

public sealed record LogEntry(
    string Category,
    LogLevel Level,
    string Message,
    IReadOnlyDictionary<string, object?> Values,
    Exception? Exception
)
{
    public bool Names(Guid messageId) =>
        Values.TryGetValue("MessageId", out var value) && Equals(value, messageId);
}
