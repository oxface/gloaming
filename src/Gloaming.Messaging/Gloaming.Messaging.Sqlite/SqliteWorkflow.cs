using System.Data.Common;
using Gloaming.AdoNet.StorageAuthoring;
using Gloaming.Messaging.StorageAuthoring;

namespace Gloaming.Messaging.Sqlite;

/// <summary>SQLite workflows of one definition in one table, on the caller's transaction.</summary>
/// <remarks>
/// <see cref="Workflow{TStore, TStart, TState}"/> holds the rules of a turn; this class issues the
/// SQLite statements. A turn takes the database write lock before it reads, so a competing turn
/// waits up to the connection's default timeout and then fails with SQLITE_BUSY. The object holds
/// only the table identity, the outbox and the definition and opens no connection, so it can be
/// constructed directly or registered with
/// <see cref="SqliteWorkflowServiceCollectionExtensions.AddSqliteWorkflow{TStore, TStart, TState}"/>.
/// </remarks>
/// <typeparam name="TStore">The key naming the module's outbox registration.</typeparam>
/// <typeparam name="TStart">The input that starts a workflow.</typeparam>
/// <typeparam name="TState">The consumer's state.</typeparam>
public sealed class SqliteWorkflow<TStore, TStart, TState> : Workflow<TStore, TStart, TState>
    where TStart : class
    where TState : class
{
    private const string Columns =
        "workflow_type, id, tenant_key, definition_version, version, status, continuation_name, "
        + "pending_command_id, initial_input, state, operations";

    private const string Identity = "workflow_type = @type AND id = @id AND tenant_key IS @tenant";

    private readonly string _table;

    /// <summary>Binds the definition to its table and outbox without opening a connection.</summary>
    /// <param name="table">The workflow table, created from
    /// <see cref="SqliteMessagingSchema.CreateWorkflowTableSql"/>.</param>
    /// <param name="outbox">The module's outbox in the same database, which stores each returned
    /// request.</param>
    /// <param name="definition">The definition whose handlers run.</param>
    public SqliteWorkflow(
        StorageTable table,
        IOutbox<TStore> outbox,
        WorkflowDefinition<TStart, TState> definition
    )
        : base(outbox, definition)
    {
        _table = SqliteSql.Quote(table);
    }

    /// <inheritdoc />
    protected override async Task<RetainedWorkflow?> FindAsync(
        DbTransaction transaction,
        string workflowType,
        WorkflowKey key,
        bool forTurn,
        CancellationToken cancellationToken
    )
    {
        DriverTransaction.RequireOpen(transaction, forTurn ? "A workflow turn" : "A workflow read");

        // The write lock also waits for an open start, so WaitForOpenStartAsync has nothing to do.
        if (forTurn)
            await SqliteSql.TakeWriteLockAsync(transaction, _table, "version", cancellationToken);

        await using var command = SqliteSql.Command(
            transaction,
            $"SELECT {Columns} FROM {_table} WHERE {Identity}"
        );
        IdentityParameters(command, workflowType, key.Id, key.TenantKey);
        await using var reader = await DatabaseCancellation.ExecuteReaderAsync(
            command,
            cancellationToken
        );
        if (!await DatabaseCancellation.ReadAsync(reader, cancellationToken))
            return null;

        return new(
            reader.GetString(0),
            SqliteSql.Id(reader, 1, _table),
            SqliteSql.Text(reader, 2),
            reader.GetInt32(3),
            reader.GetInt64(4),
            (WorkflowStatus)reader.GetInt32(5),
            SqliteSql.Text(reader, 6),
            reader.IsDBNull(7) ? null : SqliteSql.Id(reader, 7, _table),
            reader.GetString(8),
            reader.GetString(9),
            reader.GetString(10)
        );
    }

    /// <inheritdoc />
    protected override async Task<bool> TryInsertAsync(
        DbTransaction transaction,
        RetainedWorkflow workflow,
        CancellationToken cancellationToken
    )
    {
        await using var command = SqliteSql.Command(
            transaction,
            $"""
            INSERT INTO {_table} ({Columns}, completed_at)
            VALUES (@type, @id, @tenant, @definition, @version, @status, @continuation, @command,
                    @input, @state, @operations,
                    CASE WHEN @status = 2 THEN {SqliteSql.Now} END)
            ON CONFLICT (workflow_type, id) DO NOTHING
            """
        );
        IdentityParameters(command, workflow.WorkflowType, workflow.Id, workflow.TenantKey);
        ProgressParameters(command, workflow);
        SqliteSql.Parameter(command, "definition", workflow.DefinitionVersion);
        SqliteSql.Parameter(command, "input", workflow.InitialInput);
        return await DatabaseCancellation.ExecuteNonQueryAsync(command, cancellationToken) == 1;
    }

    /// <inheritdoc />
    protected override async Task<bool> TryUpdateAsync(
        DbTransaction transaction,
        RetainedWorkflow workflow,
        CancellationToken cancellationToken
    )
    {
        await using var command = SqliteSql.Command(
            transaction,
            $"""
            UPDATE {_table} SET version = @version, status = @status,
              continuation_name = @continuation, pending_command_id = @command,
              state = @state, operations = @operations,
              completed_at = CASE WHEN @status = 2 THEN {SqliteSql.Now} END
            WHERE {Identity} AND version = @version - 1
            """
        );
        IdentityParameters(command, workflow.WorkflowType, workflow.Id, workflow.TenantKey);
        ProgressParameters(command, workflow);
        return await DatabaseCancellation.ExecuteNonQueryAsync(command, cancellationToken) == 1;
    }

    private static void IdentityParameters(
        DbCommand command,
        string workflowType,
        Guid id,
        string? tenantKey
    )
    {
        SqliteSql.Parameter(command, "type", workflowType);
        SqliteSql.Parameter(command, "id", id);
        SqliteSql.Parameter(command, "tenant", tenantKey);
    }

    // The values every turn writes.
    private static void ProgressParameters(DbCommand command, RetainedWorkflow workflow)
    {
        SqliteSql.Parameter(command, "version", workflow.Version);
        SqliteSql.Parameter(command, "status", (int)workflow.Status);
        SqliteSql.Parameter(command, "continuation", workflow.ContinuationName);
        SqliteSql.Parameter(command, "command", workflow.PendingCommandId);
        SqliteSql.Parameter(command, "state", workflow.State);
        SqliteSql.Parameter(command, "operations", workflow.Operations);
    }
}
