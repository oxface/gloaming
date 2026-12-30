namespace Gloaming.Messaging.StorageBehaviour;

internal static class StoredTime
{
    // A stored time as the driver reads it: SQLite holds Unix milliseconds.
    public static DateTimeOffset Read(object stored) =>
        stored switch
        {
            DateTimeOffset time => time,
            DateTime time => new DateTimeOffset(time),
            long milliseconds => DateTimeOffset.FromUnixTimeMilliseconds(milliseconds),
            _ => throw new InvalidOperationException($"{stored} is not a stored time."),
        };
}
