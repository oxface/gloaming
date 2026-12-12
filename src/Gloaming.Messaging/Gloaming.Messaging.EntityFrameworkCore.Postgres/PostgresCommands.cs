using System.Data;
using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Gloaming.Messaging.EntityFrameworkCore.Postgres;

// Native command construction shared by the fixed-table stores. Commands run on the context's
// connection inside the caller's transaction, with the context's command timeout or 30 seconds.
internal static class PostgresCommands
{
    internal static DbCommand Create(
        DbContext database,
        IDbContextTransaction transaction,
        string sql
    )
    {
        var command = database.Database.GetDbConnection().CreateCommand();
        command.Transaction = transaction.GetDbTransaction();
        command.CommandText = sql;
        command.CommandTimeout = database.Database.GetCommandTimeout() ?? 30;
        return command;
    }

    // Null binds SQL NULL typed as text; callers pass null only for optional text values.
    internal static void Parameter(DbCommand command, string name, object? value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value ?? DBNull.Value;
        if (value is null)
            parameter.DbType = DbType.String;

        command.Parameters.Add(parameter);
    }
}
