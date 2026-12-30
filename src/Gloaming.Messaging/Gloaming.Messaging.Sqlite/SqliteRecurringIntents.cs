using System.Data.Common;
using Gloaming.AdoNet.StorageAuthoring;
using Gloaming.Messaging.StorageAuthoring;

namespace Gloaming.Messaging.Sqlite;

/// <summary>SQLite recurring generations in one table, on the caller's transaction.</summary>
/// <remarks>
/// <see cref="RecurringIntents{TStore}"/> holds the operations; this class issues the SQLite
/// statements. Planning and stopping take the database write lock before they read, so a competing
/// call waits up to the connection's default timeout and then fails with SQLITE_BUSY. The object
/// holds only the table identity and the due intents and opens no connection, so it can be
/// constructed directly or registered with
/// <see cref="SqliteRecurringIntentsServiceCollectionExtensions.AddSqliteRecurringIntents{TStore}"/>.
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
        DbTransaction transaction,
        RecurringIntentKey key,
        RetainedRecurringIntent generation,
        CancellationToken cancellationToken
    )
    {
        DriverTransaction.RequireOpen(transaction, "Registering a recurring generation");

        await using var command = SqliteSql.Command(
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
        await DatabaseCancellation.ExecuteNonQueryAsync(command, cancellationToken);
    }

    /// <inheritdoc />
    protected override async Task<RetainedRecurringIntent?> LockAsync(
        DbTransaction transaction,
        RecurringIntentKey key,
        CancellationToken cancellationToken
    )
    {
        DriverTransaction.RequireOpen(transaction, "Planning or stopping a recurring generation");

        await SqliteSql.TakeWriteLockAsync(transaction, _table, "state", cancellationToken);
        await using var command = SqliteSql.Command(
            transaction,
            $"SELECT definition, progress, state FROM {_table} WHERE {Identity}"
        );
        IdentityParameters(command, key);
        await using var reader = await DatabaseCancellation.ExecuteReaderAsync(
            command,
            cancellationToken
        );
        return await DatabaseCancellation.ReadAsync(reader, cancellationToken)
            ? new(
                reader.GetString(0),
                reader.GetString(1),
                (RecurringIntentState)reader.GetInt32(2)
            )
            : null;
    }

    /// <inheritdoc />
    protected override async Task UpdateAsync(
        DbTransaction transaction,
        RecurringIntentKey key,
        RetainedRecurringIntent generation,
        CancellationToken cancellationToken
    )
    {
        await using var command = SqliteSql.Command(
            transaction,
            $"""
            UPDATE {_table} SET progress = @progress, state = @state,
              stopped_at = CASE WHEN @state = 3 THEN {SqliteSql.Now} END
            WHERE {Identity}
            """
        );
        IdentityParameters(command, key);
        ProgressParameters(command, generation);
        await DatabaseCancellation.ExecuteNonQueryAsync(command, cancellationToken);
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
