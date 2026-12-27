namespace Gloaming.EventSourcing.EntityFrameworkCore;

/// <summary>The consumer's conversion between an aggregate and its inline state row.</summary>
/// <typeparam name="TAggregate">The aggregate.</typeparam>
/// <typeparam name="TInlineStateRecord">The mapped state row.</typeparam>
public abstract class AggregateStateMapping<TAggregate, TInlineStateRecord>
    where TAggregate : class
    where TInlineStateRecord : class, IInlineStateRecord
{
    /// <summary>Returns the aggregate that a stored state row describes, without replaying
    /// events.</summary>
    /// <param name="stateRow">The stored row.</param>
    /// <returns>The aggregate, at the row's version and without pending events.</returns>
    public abstract TAggregate ToAggregate(TInlineStateRecord stateRow);

    /// <summary>Returns a new, untracked row that holds the aggregate's state.</summary>
    /// <remarks>The store sets the row's key, version and recorded time. Leave the row's navigations
    /// empty and set the foreign key property of a reference: the store refuses a row with a filled
    /// one.</remarks>
    /// <param name="aggregate">The aggregate.</param>
    /// <returns>A new row that the context does not track.</returns>
    public abstract TInlineStateRecord ToRow(TAggregate aggregate);
}
