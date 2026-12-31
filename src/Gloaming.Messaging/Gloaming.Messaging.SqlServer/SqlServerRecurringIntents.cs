using System.Data.Common;
using Gloaming.AdoNet.StorageAuthoring;
using Gloaming.Messaging.StorageAuthoring;

namespace Gloaming.Messaging.SqlServer;

/// <summary>SQL Server recurring generations in one table, on the caller's transaction.</summary>
/// <remarks>
/// <see cref="RecurringIntents{TStore}"/> holds the operations; this class issues the SQL Server
/// statements. Registration accepts any isolation; planning and stopping require ReadCommitted,
/// because they decide on what a transaction they waited for committed. The object holds only the
/// table identity and the due intents and opens no connection, so it can be constructed directly or
/// registered with
/// <see cref="SqlServerRecurringIntentsServiceCollectionExtensions.AddSqlServerRecurringIntents{TStore}"/>.
/// </remarks>
/// <typeparam name="TStore">The key naming the module's registration; also the due intents' store
/// key.</typeparam>
public sealed class SqlServerRecurringIntents<TStore> : RecurringIntents<TStore>
{
    private const string Identity =
        "scope_key = @scope AND schedule_id = @schedule AND generation_id = @generation";

    private readonly string _table;

    /// <summary>Binds the operations to their table without opening a connection.</summary>
    /// <param name="table">The generation table, created from
    /// <see cref="SqlServerMessagingSchema.CreateRecurringIntentTableSql"/>.</param>
    /// <param name="dueIntents">The module's due intents in the same database, which occurrences are
    /// staged into and suppressed in.</param>
    /// <exception cref="ArgumentException">A name is longer than 128 UTF-16 code units.</exception>
    public SqlServerRecurringIntents(StorageTable table, IDueIntents<TStore> dueIntents)
        : base(dueIntents)
    {
        _table = SqlServerSql.Quote(table);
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

        await using var command = SqlServerSql.Command(
            transaction,
            $"""
            INSERT INTO {_table}
              (scope_key, schedule_id, generation_id, definition, progress, state)
            VALUES (@scope, @schedule, @generation, @definition, @progress, @state)
            """
        );
        IdentityParameters(command, key);
        ProgressParameters(command, generation);
        SqlServerSql.Parameter(command, "definition", generation.Definition);
        await DriverCallCancellation.ExecuteNonQueryAsync(command, cancellationToken);
    }

    /// <inheritdoc />
    protected override async Task<RetainedRecurringIntent?> LockAsync(
        DbTransaction transaction,
        RecurringIntentKey key,
        CancellationToken cancellationToken
    )
    {
        DriverTransaction.RequireReadCommitted(
            transaction,
            "Planning or stopping a recurring generation"
        );

        // UPDLOCK waits for a holder, also under READ_COMMITTED_SNAPSHOT, and then reads the row it
        // committed. It waits for the row of an uncommitted registration too.
        await using var command = SqlServerSql.Command(
            transaction,
            $"""
            SELECT definition, progress, state FROM {_table} WITH (UPDLOCK, ROWLOCK)
            WHERE {Identity}
            """
        );
        IdentityParameters(command, key);
        var rows = await DriverRows.ReadAsync(
            command,
            reader => new RetainedRecurringIntent(
                reader.GetString(0),
                reader.GetString(1),
                (RecurringIntentState)reader.GetInt32(2)
            ),
            cancellationToken
        );
        return rows.Count > 0 ? rows[0] : null;
    }

    /// <inheritdoc />
    protected override async Task UpdateAsync(
        DbTransaction transaction,
        RecurringIntentKey key,
        RetainedRecurringIntent generation,
        CancellationToken cancellationToken
    )
    {
        await using var command = SqlServerSql.Command(
            transaction,
            $"""
            {SqlServerSql.DeclareNow}
            UPDATE {_table} SET progress = @progress, state = @state,
              stopped_at = CASE WHEN @state = 3 THEN {SqlServerSql.Now} END
            WHERE {Identity}
            """
        );
        IdentityParameters(command, key);
        ProgressParameters(command, generation);
        await DriverCallCancellation.ExecuteNonQueryAsync(command, cancellationToken);
    }

    private static void IdentityParameters(DbCommand command, RecurringIntentKey key)
    {
        SqlServerSql.Parameter(command, "scope", key.ScopeKey);
        SqlServerSql.Parameter(command, "schedule", key.ScheduleId);
        SqlServerSql.Parameter(command, "generation", key.GenerationId);
    }

    private static void ProgressParameters(DbCommand command, RetainedRecurringIntent generation)
    {
        SqlServerSql.Parameter(command, "progress", generation.Progress);
        SqlServerSql.Parameter(command, "state", (int)generation.State);
    }
}
