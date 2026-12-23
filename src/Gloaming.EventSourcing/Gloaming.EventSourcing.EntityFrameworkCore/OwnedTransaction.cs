using System.Runtime.ExceptionServices;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.EventSourcing.EntityFrameworkCore;

// How an operation that owns its scope and transaction commits and cleans up.
internal static class OwnedTransaction
{
    // Takes no token: callers check theirs first, and a commit that has begun runs to its outcome,
    // so only a failure leaves that outcome unknown.
    internal static async Task CommitAsync(IDbContextTransaction transaction)
    {
        try
        {
            await transaction.CommitAsync(CancellationToken.None);
        }
        catch (Exception failure)
        {
            throw new CommitNotConfirmedException(failure);
        }
    }

    // Disposes both after an outcome. A cleanup failure is returned beside an acknowledged commit,
    // which it cannot undo, and thrown when nothing was committed.
    internal static async Task<Exception?> CompleteAsync(
        IDbContextTransaction? transaction,
        AsyncServiceScope? scope,
        bool committed
    )
    {
        var failure = await DisposeAsync(transaction, scope);
        if (failure is not null && !committed)
            ExceptionDispatchInfo.Throw(failure);

        return failure;
    }

    // Attempts both disposals and returns what they threw.
    internal static async Task<Exception?> DisposeAsync(
        IDbContextTransaction? transaction,
        AsyncServiceScope? scope
    )
    {
        Exception? first = null;
        try
        {
            if (transaction is not null)
                await transaction.DisposeAsync();
        }
        catch (Exception failure)
        {
            first = failure;
        }

        try
        {
            if (scope is { } created)
                await created.DisposeAsync();
        }
        catch (Exception failure)
        {
            return first is null ? failure : new AggregateException(first, failure);
        }

        return first;
    }
}
