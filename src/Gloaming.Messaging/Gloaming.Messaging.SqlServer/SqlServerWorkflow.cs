using System.Data.Common;
using Gloaming.Messaging.StorageAuthoring;

namespace Gloaming.Messaging.SqlServer;

/// <summary>SQL Server workflows of one definition in one table, on the caller's transaction.</summary>
/// <remarks>
/// <see cref="Workflow{TStore, TStart, TState}"/> holds the rules of a turn; this class issues the
/// SQL Server statements. A turn requires ReadCommitted, because it decides on what a transaction
/// it waited for committed; a read accepts any isolation. The object holds only the table identity,
/// the outbox and the definition and opens no connection, so it can be constructed directly or
/// registered with
/// <see cref="SqlServerWorkflowServiceCollectionExtensions.AddSqlServerWorkflow{TStore, TStart, TState}"/>.
/// </remarks>
/// <typeparam name="TStore">The key naming the module's outbox registration.</typeparam>
/// <typeparam name="TStart">The input that starts a workflow.</typeparam>
/// <typeparam name="TState">The consumer's state.</typeparam>
public sealed class SqlServerWorkflow<TStore, TStart, TState> : Workflow<TStore, TStart, TState>
    where TStart : class
    where TState : class
{
    private const string Columns =
        "workflow_type, id, tenant_key, definition_version, version, status, continuation_name, "
        + "pending_command_id, initial_input, state, operations";

    private const string Identity =
        "workflow_type = @type AND id = @id AND tenant_key IS NOT DISTINCT FROM @tenant";

    private readonly string _table;

    /// <summary>Binds the definition to its table and outbox without opening a connection.</summary>
    /// <param name="table">The workflow table, created from
    /// <see cref="SqlServerMessagingSchema.CreateWorkflowTableSql"/>.</param>
    /// <param name="outbox">The module's outbox in the same database, which stores each returned
    /// request.</param>
    /// <param name="definition">The definition whose methods run.</param>
    /// <exception cref="ArgumentException">A name is longer than 128 characters.</exception>
    public SqlServerWorkflow(
        StorageTable table,
        IOutbox<TStore> outbox,
        WorkflowDefinition<TStart, TState> definition
    )
        : base(outbox, definition)
    {
        _table = SqlServerSql.Quote(table);
    }

    /// <inheritdoc />
    protected override void RequireLocking(DbTransaction transaction) =>
        SqlServerSql.RequireTransaction(transaction, "A workflow turn", readCommitted: true);

    /// <inheritdoc />
    protected override async Task<RetainedWorkflow?> FindAsync(
        DbConnection connection,
        DbTransaction transaction,
        string workflowType,
        WorkflowKey key,
        bool forTurn,
        CancellationToken cancellationToken
    )
    {
        SqlServerSql.RequireTransaction(transaction, "A workflow read", readCommitted: false);

        // UPDLOCK waits for a competing turn, also under READ_COMMITTED_SNAPSHOT, and then reads the
        // row it committed.
        await using var command = SqlServerSql.Command(
            connection,
            transaction,
            $"""
            SELECT {Columns} FROM {_table} {(forTurn ? "WITH (UPDLOCK, ROWLOCK)" : "")}
            WHERE {Identity}
            """
        );
        IdentityParameters(command, workflowType, key.Id, key.TenantKey);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            return null;

        return new(
            reader.GetString(0),
            reader.GetGuid(1),
            SqlServerSql.Text(reader, 2),
            reader.GetInt32(3),
            reader.GetInt64(4),
            (WorkflowStatus)reader.GetInt32(5),
            SqlServerSql.Text(reader, 6),
            reader.IsDBNull(7) ? null : reader.GetGuid(7),
            reader.GetString(8),
            reader.GetString(9),
            reader.GetString(10)
        );
    }

    // The locking read already waited: UPDLOCK waits for an uncommitted row.
    /// <inheritdoc />
    protected override Task<bool> WaitForOpenStartAsync(
        DbConnection connection,
        DbTransaction transaction,
        string workflowType,
        WorkflowKey key,
        CancellationToken cancellationToken
    ) => Task.FromResult(false);

    /// <inheritdoc />
    protected override async Task<bool> TryInsertAsync(
        DbConnection connection,
        DbTransaction transaction,
        RetainedWorkflow workflow,
        CancellationToken cancellationToken
    )
    {
        // SQL Server has no ON CONFLICT. UPDLOCK and HOLDLOCK keep the key range locked from the check
        // to the insert, so a competing start of the same ID waits here instead of failing on the key.
        await using var command = SqlServerSql.Command(
            connection,
            transaction,
            $"""
            INSERT INTO {_table} ({Columns})
            SELECT @type, @id, @tenant, @definition, @version, @status, @continuation,
                   CAST(@command AS uniqueidentifier), @input, @state, @operations
            WHERE NOT EXISTS (
                SELECT 1 FROM {_table} WITH (UPDLOCK, HOLDLOCK)
                WHERE workflow_type = @type AND id = @id
            )
            """
        );
        IdentityParameters(command, workflow.WorkflowType, workflow.Id, workflow.TenantKey);
        ProgressParameters(command, workflow);
        SqlServerSql.Parameter(command, "definition", workflow.DefinitionVersion);
        SqlServerSql.Parameter(command, "input", workflow.InitialInput);
        return await SqlServerSql.ExecuteCountAsync(command, cancellationToken) == 1;
    }

    /// <inheritdoc />
    protected override async Task<bool> TryUpdateAsync(
        DbConnection connection,
        DbTransaction transaction,
        RetainedWorkflow workflow,
        CancellationToken cancellationToken
    )
    {
        await using var command = SqlServerSql.Command(
            connection,
            transaction,
            $"""
            UPDATE {_table} SET version = @version, status = @status,
              continuation_name = @continuation, pending_command_id = CAST(@command AS uniqueidentifier),
              state = @state, operations = @operations
            WHERE {Identity} AND version = @version - 1
            """
        );
        IdentityParameters(command, workflow.WorkflowType, workflow.Id, workflow.TenantKey);
        ProgressParameters(command, workflow);
        return await SqlServerSql.ExecuteCountAsync(command, cancellationToken) == 1;
    }

    private static void IdentityParameters(
        DbCommand command,
        string workflowType,
        Guid id,
        string? tenantKey
    )
    {
        SqlServerSql.Parameter(command, "type", workflowType);
        SqlServerSql.Parameter(command, "id", id);
        SqlServerSql.Parameter(command, "tenant", tenantKey);
    }

    // The values every turn writes.
    private static void ProgressParameters(DbCommand command, RetainedWorkflow workflow)
    {
        SqlServerSql.Parameter(command, "version", workflow.Version);
        SqlServerSql.Parameter(command, "status", (int)workflow.Status);
        SqlServerSql.Parameter(command, "continuation", workflow.ContinuationName);
        SqlServerSql.Parameter(command, "command", workflow.PendingCommandId);
        SqlServerSql.Parameter(command, "state", workflow.State);
        SqlServerSql.Parameter(command, "operations", workflow.Operations);
    }
}
