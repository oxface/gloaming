namespace Gloaming.EventSourcing.EventStoreBehaviour;

// A consumer row that belongs to no stream; one save may write it beside an append.
public sealed class LedgerLabel
{
    public string Name { get; set; } = null!;
}
