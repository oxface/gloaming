using Gloaming.EventSourcing.EntityFrameworkCore;

namespace Gloaming.EventSourcing.CounterStorage;

public sealed class EventStreamRecord : IEventStreamRecord
{
    public Guid Id { get; set; }
    public string StreamType { get; set; } = null!;
    public long Version { get; set; }
    public Guid ConcurrencyStamp { get; set; } = Guid.NewGuid();

    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public string? Description { get; set; }
}
