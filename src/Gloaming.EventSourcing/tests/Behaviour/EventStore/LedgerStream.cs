using System.Diagnostics.CodeAnalysis;
using Gloaming.EventSourcing.EntityFrameworkCore;

namespace Gloaming.EventSourcing.EventStoreBehaviour;

[SuppressMessage(
    "Naming",
    "CA1711",
    Justification = "The consumer names its event-stream header record."
)]
public sealed class LedgerStream : IEventStreamRecord
{
    public Guid Id { get; set; }
    public string StreamType { get; set; } = null!;
    public long Version { get; set; }
    public Guid ConcurrencyStamp { get; set; } = Guid.NewGuid();

    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}
