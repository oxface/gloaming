using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Gloaming.Agents.Behaviour;

// The text of each command that EF is about to send for the caller's context and the stores' own.
public sealed class SentCommands : DbCommandInterceptor
{
    public List<string> Texts { get; } = [];

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<DbDataReader> result,
        CancellationToken cancellationToken = default
    )
    {
        Texts.Add(command.CommandText);
        return ValueTask.FromResult(result);
    }

    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default
    )
    {
        Texts.Add(command.CommandText);
        return ValueTask.FromResult(result);
    }
}
