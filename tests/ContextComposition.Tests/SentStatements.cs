using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Gloaming.ContextCompositionTests;

// Counts the statements that EF is about to send asynchronously.
internal sealed class SentStatements : DbCommandInterceptor
{
    internal int Count { get; private set; }

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<DbDataReader> result,
        CancellationToken cancellationToken = default
    )
    {
        Count++;
        return ValueTask.FromResult(result);
    }

    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default
    )
    {
        Count++;
        return ValueTask.FromResult(result);
    }
}
