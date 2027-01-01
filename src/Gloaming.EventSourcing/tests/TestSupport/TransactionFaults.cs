using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Gloaming.EventSourcing.TestSupport;

// Fails the first visits to one point of a context's transaction, each with a new failure, and
// records what every attempt did. One instance serves all contexts of a test.
public sealed class TransactionFaults(FaultPoint point, Func<Exception> failure, int count = 1)
    : IDbTransactionInterceptor,
        IDbCommandInterceptor,
        ISaveChangesInterceptor
{
    // The context of each transaction that was begun, in order.
    public List<DbContext> Begun { get; } = [];

    // The failures thrown so far.
    public List<Exception> Thrown { get; } = [];

    public int Commits { get; private set; }

    ValueTask<DbTransaction> IDbTransactionInterceptor.TransactionStartedAsync(
        DbConnection connection,
        TransactionEndEventData eventData,
        DbTransaction result,
        CancellationToken cancellationToken
    )
    {
        Begun.Add(eventData.Context!);
        Visit(FaultPoint.Begun);
        return ValueTask.FromResult(result);
    }

    ValueTask<InterceptionResult<DbDataReader>> IDbCommandInterceptor.ReaderExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<DbDataReader> result,
        CancellationToken cancellationToken
    )
    {
        if (eventData.CommandSource == CommandSource.LinqQuery)
            Visit(FaultPoint.Read);

        return ValueTask.FromResult(result);
    }

    ValueTask<InterceptionResult<int>> ISaveChangesInterceptor.SavingChangesAsync(
        DbContextEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken
    )
    {
        Visit(FaultPoint.Saving);
        return ValueTask.FromResult(result);
    }

    ValueTask<int> ISaveChangesInterceptor.SavedChangesAsync(
        SaveChangesCompletedEventData eventData,
        int result,
        CancellationToken cancellationToken
    )
    {
        Visit(FaultPoint.Saved);
        return ValueTask.FromResult(result);
    }

    ValueTask<InterceptionResult> IDbTransactionInterceptor.TransactionCommittingAsync(
        DbTransaction transaction,
        TransactionEventData eventData,
        InterceptionResult result,
        CancellationToken cancellationToken
    )
    {
        Commits++;
        Visit(FaultPoint.NotCommitted);
        return ValueTask.FromResult(result);
    }

    Task IDbTransactionInterceptor.TransactionCommittedAsync(
        DbTransaction transaction,
        TransactionEndEventData eventData,
        CancellationToken cancellationToken
    )
    {
        Visit(FaultPoint.Committed);
        return Task.CompletedTask;
    }

    private void Visit(FaultPoint visited)
    {
        if (visited != point || Thrown.Count == count)
            return;

        var thrown = failure();
        Thrown.Add(thrown);
        throw thrown;
    }
}
