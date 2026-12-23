using System.Data;
using System.Data.Common;
using System.Text;
using Npgsql;

namespace Gloaming.Messaging.Recurrence.EntityFrameworkCore.Postgres;

// The generation table's three statements, on the caller's transaction.
internal sealed class RecurrenceStorage
{
    private readonly string _table;

    internal RecurrenceStorage(StorageTable table) => _table = Quote(table);

    // PostgreSQL truncates identifiers longer than 63 bytes, which would silently alias two tables.
    internal static string Quote(StorageTable table)
    {
        ArgumentNullException.ThrowIfNull(table);
        if (
            Encoding.UTF8.GetByteCount(table.Schema) > 63
            || Encoding.UTF8.GetByteCount(table.Name) > 63
        )
            throw new ArgumentException(
                "Use PostgreSQL identifiers of at most 63 UTF-8 bytes.",
                nameof(table)
            );

        using var identifiers = new NpgsqlCommandBuilder();
        return identifiers.QuoteIdentifier(table.Schema)
            + "."
            + identifiers.QuoteIdentifier(table.Name);
    }

    internal async Task InsertAsync(
        DbTransaction transaction,
        RecurringIntentKey key,
        RecurringIntentRecord generation,
        CancellationToken cancellationToken
    )
    {
        await using var command = Command(
            transaction,
            key,
            $"""
            INSERT INTO {_table}
              (scope_key, schedule_id, generation_id, definition, progress, state)
            VALUES (@scope, @schedule, @generation, @definition, @progress, @state)
            """,
            readCommitted: false
        );
        Parameter(command, "definition", generation.Definition);
        Parameter(command, "progress", generation.Progress);
        Parameter(command, "state", (int)generation.State);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    // Holds the row until the caller's transaction ends, so the update that follows needs no
    // version of its own.
    internal async Task<RecurringIntentRecord> LockAsync(
        DbTransaction transaction,
        RecurringIntentKey key,
        CancellationToken cancellationToken
    )
    {
        await using var command = Command(
            transaction,
            key,
            $"""
            SELECT definition, progress, state FROM {_table}
            WHERE scope_key = @scope AND schedule_id = @schedule AND generation_id = @generation
            FOR UPDATE
            """,
            readCommitted: true
        );
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new(
                reader.GetString(0),
                reader.GetString(1),
                (RecurringIntentState)reader.GetInt32(2)
            )
            : throw new InvalidOperationException(
                "The retained recurrence generation does not exist."
            );
    }

    internal async Task UpdateAsync(
        DbTransaction transaction,
        RecurringIntentKey key,
        RecurringIntentRecord generation,
        CancellationToken cancellationToken
    )
    {
        await using var command = Command(
            transaction,
            key,
            $"""
            UPDATE {_table} SET progress = @progress, state = @state
            WHERE scope_key = @scope AND schedule_id = @schedule AND generation_id = @generation
            """,
            readCommitted: true
        );
        Parameter(command, "progress", generation.Progress);
        Parameter(command, "state", (int)generation.State);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static DbCommand Command(
        DbTransaction transaction,
        RecurringIntentKey key,
        string sql,
        bool readCommitted
    )
    {
        if (
            System.Transactions.Transaction.Current is not null
            || (readCommitted && transaction.IsolationLevel != IsolationLevel.ReadCommitted)
        )
            throw new InvalidOperationException(
                readCommitted
                    ? "Planning or stopping a generation requires the caller's open ReadCommitted transaction without an ambient transaction."
                    : "Registering a generation requires the caller's open transaction without an ambient transaction."
            );

        var connection = transaction.Connection
            ?? throw new InvalidOperationException("The caller's transaction has ended.");
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        Parameter(command, "scope", key.ScopeKey);
        Parameter(command, "schedule", key.ScheduleId);
        Parameter(command, "generation", key.GenerationId);
        return command;
    }

    private static void Parameter(DbCommand command, string name, object value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }
}
