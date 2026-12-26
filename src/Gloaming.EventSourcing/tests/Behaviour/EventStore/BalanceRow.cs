using System.Text.Json;
using Gloaming.EventSourcing.EntityFrameworkCore;

namespace Gloaming.EventSourcing.EventStoreBehaviour;

// The inline key name is consumer-selected; the library resolves it from the mapped foreign key.
public sealed class BalanceRow : IInlineStateRecord
{
    public Guid LedgerId { get; set; }
    public long Version { get; set; }
    public DateTimeOffset RecordedAt { get; set; }
    public JsonElement State { get; set; }
}
