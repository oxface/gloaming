using System.Data.Common;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore.Diagnostics;
using static Gloaming.EventSourcing.EventStoreBehaviour.RebuildConsumer;

namespace Gloaming.EventSourcing.EventStoreBehaviour;

// Takes a lock in another session just before the context's first command that contains the text, so
// that this command waits on the server and every earlier one passes.
public sealed class CommandHold(
    TestDatabase provider,
    string connection,
    string lockSql,
    string beforeCommand
) : DbCommandInterceptor, IAsyncDisposable
{
    private DbConnection? _holder;

    public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<DbDataReader> result,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(command);

        if (
            _holder is null
            && command.CommandText.Contains(beforeCommand, StringComparison.Ordinal)
        )
        {
            _holder = provider.Connect(connection);
            await _holder.OpenAsync(Token);
            await using var hold = _holder.CreateCommand();
            // Held until the connection closes.
            hold.Transaction = await _holder.BeginTransactionAsync(Token);
            hold.CommandText = lockSql;
            await hold.ExecuteNonQueryAsync(Token);
        }

        return result;
    }

    public async ValueTask DisposeAsync()
    {
        if (_holder is not null)
            await _holder.DisposeAsync();
    }
}
