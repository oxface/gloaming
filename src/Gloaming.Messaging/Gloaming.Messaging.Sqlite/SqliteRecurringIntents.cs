using System.Data.Common;
using Gloaming.Messaging.StorageAuthoring;

namespace Gloaming.Messaging.Sqlite;

/// <summary>SQLite recurring generations in one table, on the caller's transaction.</summary>
/// <remarks>
/// <see cref="RecurringIntents{TStore}"/> holds the operations; this class issues the SQLite
/// statements. Planning and stopping take the database write lock before they read, so a competing
/// call waits up to the connection's default timeout and then fails with SQLITE_BUSY. The object
/// holds only the table identity and the due intents and opens no connection, so it can be
/// constructed directly or registered with
/// <see cref="SqliteRecurrenceServiceCollectionExtensions.AddSqliteRecurrence{TStore}"/>.
/// </remarks>
/// <typeparam name="TStore">The key naming the module's registration; also the due intents' store
/// key.</typeparam>
public sealed class SqliteRecurringIntents<TStore> : RecurringIntents<TStore>
{
    private const string Identity =
        "scope_key = @scope AND schedule_id = @schedule AND generation_id = @generation";

    private readonly string _table;

    /// <summary>Binds the operations to their table without opening a connection.</summary>
    /// <param name="table">The generation table, created from
    /// <see cref="SqliteMessagingSchema.CreateRecurringIntentTableSql"/>.</param>
    /// <param name="dueIntents">The module's due intents in the same database, which occurrences are
    /// staged into and suppressed in.</param>
    public SqliteRecurringIntents(StorageTable table, IDueIntents<TStore> dueIntents)
        : base(dueIntents)
    {
        _table = SqliteSql.Quote(table);
    }

    /// <inheritdoc />
    protected override async Task InsertAsync(
        DbConnection connection,
        DbTransaction transaction,
        RecurringIntentKey key,
        RetainedRecurringIntent generation,
        CancellationToken cancellationToken
    )
    {
        SqliteSql.RequireTransaction(transaction, "Registering a recurring generation");

        await using var command = SqliteSql.Command(
            connection,
            transaction,
            $"""
            INSERT INTO {_table}
              (scope_key, schedule_id, generation_id, definition, progress, state)
            VALUES (@scope, @schedule, @generation, @definition, @progress, @state)
            """
        );
        IdentityParameters(command, key);
        ProgressParameters(command, generation);
        SqliteSql.Parameter(command, "definition", generation.Definition);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <inheritdoc />
    protected override async Task<RetainedRecurringIntent?> LockAsync(
        DbConnection connection,
        DbTransaction transaction,
        RecurringIntentKey key,
        CancellationToken cancellationToken
    )
    {
        SqliteSql.RequireTransaction(transaction, "Planning or stopping a recurring generation");

        await SqliteSql.TakeWriteLockAsync(transaction, _table, "state", cancellationToken);
        await using var command = SqliteSql.Command(
            connection,
            transaction,
            $"SELECT definition, progress, state FROM {_table} WHERE {Identity}"
        );
        IdentityParameters(command, key);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new(
                reader.GetString(0),
                reader.GetString(1),
                (RecurringIntentState)reader.GetInt32(2)
            )
            : null;
    }

    /// <inheritdoc />
    protected override async Task UpdateAsync(
        DbConnection connection,
        DbTransaction transaction,
        RecurringIntentKey key,
        RetainedRecurringIntent generation,
        CancellationToken cancellationToken
    )
    {
        await using var command = SqliteSql.Command(
            connection,
            transaction,
            $"UPDATE {_table} SET progress = @progress, state = @state WHERE {Identity}"
        );
        IdentityParameters(command, key);
        ProgressParameters(command, generation);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static void IdentityParameters(DbCommand command, RecurringIntentKey key)
    {
        SqliteSql.Parameter(command, "scope", key.ScopeKey);
        SqliteSql.Parameter(command, "schedule", key.ScheduleId);
        SqliteSql.Parameter(command, "generation", key.GenerationId);
    }

    private static void ProgressParameters(DbCommand command, RetainedRecurringIntent generation)
    {
        SqliteSql.Parameter(command, "progress", generation.Progress);
        SqliteSql.Parameter(command, "state", (int)generation.State);
    }
}
