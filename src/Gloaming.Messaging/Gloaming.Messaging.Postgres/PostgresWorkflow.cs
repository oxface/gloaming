using System.Data.Common;
using Gloaming.AdoNet.StorageAuthoring;
using Gloaming.Messaging.StorageAuthoring;
using Npgsql;

namespace Gloaming.Messaging.Postgres;

/// <summary>PostgreSQL workflows of one definition in one table, on the caller's transaction.</summary>
/// <remarks>
/// <see cref="Workflow{TStore, TStart, TState}"/> holds the rules of a turn; this class issues the
/// PostgreSQL statements. A turn requires ReadCommitted, because it decides on what a transaction
/// it waited for committed; a read accepts any isolation. The object holds only the table identity,
/// the outbox and the definition and opens no connection, so it can be constructed directly or
/// registered with
/// <see cref="PostgresWorkflowServiceCollectionExtensions.AddPostgresWorkflow{TStore, TStart, TState}"/>.
/// </remarks>
/// <typeparam name="TStore">The key naming the module's outbox registration.</typeparam>
/// <typeparam name="TStart">The input that starts a workflow.</typeparam>
/// <typeparam name="TState">The consumer's state.</typeparam>
public sealed class PostgresWorkflow<TStore, TStart, TState> : Workflow<TStore, TStart, TState>
    where TStart : class
    where TState : class
{
    private const string Columns =
        "workflow_type, id, tenant_key, definition_version, version, status, continuation_name, "
        + "pending_command_id, initial_input, state, operations";

    private const string Identity =
        "workflow_type = @type AND id = @id AND tenant_key IS NOT DISTINCT FROM @tenant";

    // Held until the transaction ends. A hash collision only makes two transactions wait.
    private const string StartLock = "pg_advisory_xact_lock(hashtextextended(@lock, 0))";

    // Set just before the workflow's handler and released with the turn's first write.
    private const string MethodSavepoint = "gloaming_workflow_method";

    private readonly string _table;

    /// <summary>Binds the definition to its table and outbox without opening a connection.</summary>
    /// <param name="table">The workflow table, created from
    /// <see cref="PostgresMessagingSchema.CreateWorkflowTableSql"/>.</param>
    /// <param name="outbox">The module's outbox in the same database, which stores each returned
    /// request.</param>
    /// <param name="definition">The definition whose handlers run.</param>
    /// <exception cref="ArgumentException">A name is longer than 63 UTF-8 bytes.</exception>
    public PostgresWorkflow(
        StorageTable table,
        IOutbox<TStore> outbox,
        WorkflowDefinition<TStart, TState> definition
    )
        : base(outbox, definition)
    {
        _table = PostgresSql.Quote(table);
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
        if (forTurn)
            DriverTransaction.RequireReadCommitted(transaction, "A workflow turn");
        else
            DriverTransaction.RequireOpen(transaction, "A workflow read");

        // FOR UPDATE waits for a competing turn on a committed row and then reads the row it
        // committed. It can't see an uncommitted start's row; WaitForOpenStartAsync waits for that.
        await using var command = PostgresSql.Command(
            transaction,
            $"""
            SELECT {Columns} FROM {_table}
            WHERE {Identity}
            {(forTurn ? "FOR UPDATE" : "")}
            """
        );
        IdentityParameters(command, workflowType, key.Id, key.TenantKey);
        var rows = await DriverRows.ReadAsync(
            command,
            reader => new RetainedWorkflow(
                reader.GetString(0),
                reader.GetGuid(1),
                PostgresSql.Text(reader, 2),
                reader.GetInt32(3),
                reader.GetInt64(4),
                (WorkflowStatus)reader.GetInt32(5),
                PostgresSql.Text(reader, 6),
                reader.IsDBNull(7) ? null : reader.GetGuid(7),
                reader.GetString(8),
                reader.GetString(9),
                reader.GetString(10)
            ),
            cancellationToken
        );
        return rows.Count > 0 ? rows[0] : null;
    }

    /// <inheritdoc />
    protected override async Task<bool> WaitForOpenStartAsync(
        DbTransaction transaction,
        string workflowType,
        WorkflowKey key,
        CancellationToken cancellationToken
    )
    {
        // Exclusive, so that a transaction refused here can still start the workflow: two holders
        // of a shared lock would deadlock on their inserts.
        await using var command = PostgresSql.Command(transaction, $"SELECT {StartLock}");
        StartLockParameter(command, workflowType, key.Id);
        await DriverCallCancellation.ExecuteNonQueryAsync(command, cancellationToken);
        return true;
    }

    /// <inheritdoc />
    protected override async Task GuardTransactionAsync(
        DbTransaction transaction,
        CancellationToken cancellationToken
    )
    {
        await DriverCallCancellation.AwaitAndTranslateAsync(SaveAsync(), cancellationToken);

        // A driver can throw before it returns its task.
        async Task SaveAsync() => await transaction.SaveAsync(MethodSavepoint, cancellationToken);
    }

    /// <inheritdoc />
    protected override async Task<bool> TryInsertAsync(
        DbTransaction transaction,
        RetainedWorkflow workflow,
        CancellationToken cancellationToken
    )
    {
        // The row comes from the lock's result, so the lock is held before the row exists and a
        // reply or signal that doesn't see the row waits for the lock.
        await using var command = PostgresSql.Command(
            transaction,
            $"""
            RELEASE SAVEPOINT {MethodSavepoint};
            INSERT INTO {_table} ({Columns}, completed_at)
            SELECT @type, @id, @tenant, @definition, @version, @status, @continuation,
                   CAST(@command AS uuid), CAST(@input AS jsonb), CAST(@state AS jsonb),
                   CAST(@operations AS jsonb),
                   CASE WHEN @status = 2 THEN clock_timestamp() END
            FROM {StartLock}
            ON CONFLICT (workflow_type, id) DO NOTHING
            """
        );
        IdentityParameters(command, workflow.WorkflowType, workflow.Id, workflow.TenantKey);
        ProgressParameters(command, workflow);
        StartLockParameter(command, workflow.WorkflowType, workflow.Id);
        PostgresSql.Parameter(command, "definition", workflow.DefinitionVersion);
        PostgresSql.Parameter(command, "input", workflow.InitialInput);
        return await WriteAsync(command, cancellationToken);
    }

    /// <inheritdoc />
    protected override async Task<bool> TryUpdateAsync(
        DbTransaction transaction,
        RetainedWorkflow workflow,
        CancellationToken cancellationToken
    )
    {
        await using var command = PostgresSql.Command(
            transaction,
            $"""
            RELEASE SAVEPOINT {MethodSavepoint};
            UPDATE {_table} SET version = @version, status = @status,
              continuation_name = @continuation, pending_command_id = CAST(@command AS uuid),
              state = CAST(@state AS jsonb), operations = CAST(@operations AS jsonb),
              completed_at = CASE WHEN @status = 2 THEN clock_timestamp() END
            WHERE {Identity} AND version = @version - 1
            """
        );
        IdentityParameters(command, workflow.WorkflowType, workflow.Id, workflow.TenantKey);
        ProgressParameters(command, workflow);
        return await WriteAsync(command, cancellationToken);
    }

    // Npgsql hands out an ended transaction's object again for the next one on its connection, so the
    // object can't show that the handler replaced the transaction. The savepoint is gone with it,
    // and PostgreSQL then runs nothing after the failed release.
    private static async Task<bool> WriteAsync(
        DbCommand command,
        CancellationToken cancellationToken
    )
    {
        return await DriverCallCancellation.AwaitAndTranslateAsync(
            ExecuteAsync(),
            cancellationToken
        );

        async Task<bool> ExecuteAsync()
        {
            try
            {
                return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
            }
            catch (PostgresException missing)
                when (missing.SqlState == PostgresErrorCodes.InvalidSavepointSpecification)
            {
                throw new InvalidOperationException(
                    "A workflow handler must not end the caller's transaction, or release or roll back to a savepoint it did not set.",
                    missing
                );
            }
        }
    }

    // The table and the primary key. The quoted name ends itself and the ID has a fixed length, so
    // two workflows never make the same text.
    private void StartLockParameter(DbCommand command, string workflowType, Guid id) =>
        PostgresSql.Parameter(command, "lock", $"{_table}:{id:D}:{workflowType}");

    private static void IdentityParameters(
        DbCommand command,
        string workflowType,
        Guid id,
        string? tenantKey
    )
    {
        PostgresSql.Parameter(command, "type", workflowType);
        PostgresSql.Parameter(command, "id", id);
        PostgresSql.Parameter(command, "tenant", tenantKey);
    }

    // The values every turn writes.
    private static void ProgressParameters(DbCommand command, RetainedWorkflow workflow)
    {
        PostgresSql.Parameter(command, "version", workflow.Version);
        PostgresSql.Parameter(command, "status", (int)workflow.Status);
        PostgresSql.Parameter(command, "continuation", workflow.ContinuationName);
        PostgresSql.Parameter(command, "command", workflow.PendingCommandId);
        PostgresSql.Parameter(command, "state", workflow.State);
        PostgresSql.Parameter(command, "operations", workflow.Operations);
    }
}
