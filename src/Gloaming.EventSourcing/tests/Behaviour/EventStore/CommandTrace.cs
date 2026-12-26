using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Gloaming.EventSourcing.EventStoreBehaviour;

public sealed class CommandTrace : DbCommandInterceptor
{
    public List<string> Commands { get; } = [];

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<DbDataReader> result,
        CancellationToken cancellationToken = default
    )
    {
        Commands.Add(command.CommandText);
        return ValueTask.FromResult(result);
    }
}
