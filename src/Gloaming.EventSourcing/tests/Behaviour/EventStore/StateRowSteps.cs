using Gloaming.EventSourcing.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.EventSourcing.EventStoreBehaviour;

// An append and a rebuild of a StateRowStore ledger, each in a transaction of its own.
public static class StateRowSteps
{
    // Loads or starts the ledger, moves it and saves the append.
    public static async Task AppendAsync<TRow>(
        DbContext database,
        AggregateStateMapping<Ledger, TRow> mapping,
        Guid id,
        int amount,
        CancellationToken cancellationToken
    )
        where TRow : class, IInlineStateRecord
    {
        ArgumentNullException.ThrowIfNull(database);

        await using var transaction = await database.Database.BeginTransactionAsync(
            cancellationToken
        );
        var store = new StateRowStore<TRow>(database, mapping);
        var ledger = await store.GetForWritingAsync(id, cancellationToken: cancellationToken)
            ?? new Ledger(id, 0, null);
        ledger.Move(amount);
        await store.AppendAsync(ledger, cancellationToken);
        await database.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public static async Task RebuildAsync<TRow>(
        DbContext database,
        AggregateStateMapping<Ledger, TRow> mapping,
        Guid id,
        CancellationToken cancellationToken
    )
        where TRow : class, IInlineStateRecord
    {
        ArgumentNullException.ThrowIfNull(database);

        await using var transaction = await database.Database.BeginTransactionAsync(
            cancellationToken
        );
        var rebuilder = new StateRowRebuilder<TRow>(database, mapping);
        Assert.NotNull(await rebuilder.RebuildAsync(id, cancellationToken));
        await transaction.CommitAsync(cancellationToken);
    }
}
