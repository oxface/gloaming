using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Gloaming.ContextCompositionTests;

// Counts the transactions EF is about to begin, before any other interceptor can refuse them.
internal sealed class TransactionCounter : DbTransactionInterceptor
{
    private int _starting;

    internal int Starting => Volatile.Read(ref _starting);

    public override InterceptionResult<DbTransaction> TransactionStarting(
        DbConnection connection,
        TransactionStartingEventData eventData,
        InterceptionResult<DbTransaction> result
    )
    {
        Interlocked.Increment(ref _starting);
        return result;
    }

    public override ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(
        DbConnection connection,
        TransactionStartingEventData eventData,
        InterceptionResult<DbTransaction> result,
        CancellationToken cancellationToken = default
    )
    {
        Interlocked.Increment(ref _starting);
        return ValueTask.FromResult(result);
    }
}
