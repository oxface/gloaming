using System.Text.Json;
using Gloaming.Messaging;
using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Messaging.Workflows;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;

namespace Gloaming.Messaging.Workflows.EntityFrameworkCore;

/// <summary>Executes explicit continuations and tracks state/request changes in the owning native EF transaction.</summary>
public sealed class EfWorkflow<TDbContext, TStart, TState> : IWorkflow<TStart, TState>
    where TDbContext : DbContext
    where TStart : class
    where TState : class
{
    private readonly TDbContext database;
    private readonly IOutbox<TDbContext> outbox;
    private readonly WorkflowDefinition<TStart, TState> definition;

    /// <summary>
    /// Bind the owning context, its typed outbox and immutable definition. No database I/O occurs
    /// here; the context's workflow table must keep what <c>ConfigureWorkflows</c> maps.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// The context does not map the workflow table, or its mapping differs from what
    /// <c>ConfigureWorkflows</c> maps beyond the additions the provided-table check accepts.
    /// </exception>
    public EfWorkflow(
        TDbContext database,
        IOutbox<TDbContext> outbox,
        WorkflowDefinition<TStart, TState> definition
    )
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(outbox);
        ArgumentNullException.ThrowIfNull(definition);

        RequireMapping(database);
        this.database = database;
        this.outbox = outbox;
        this.definition = definition;
    }

    /// <inheritdoc />
    public Task<WorkflowSnapshot<TState>> StartAsync(
        WorkflowKey key,
        TStart input,
        CancellationToken cancellationToken = default
    ) => Latched(() => Start(key, input, cancellationToken));

    /// <inheritdoc />
    public Task<WorkflowSnapshot<TState>> HandleReplyAsync(
        WorkflowKey key,
        IncomingMessage reply,
        CancellationToken cancellationToken = default
    ) => Latched(() => HandleReply(key, reply, cancellationToken));

    /// <inheritdoc />
    public Task<WorkflowSnapshot<TState>> SignalAsync<TSignal>(
        WorkflowKey key,
        TSignal signal,
        CancellationToken cancellationToken = default
    )
        where TSignal : class => Latched(() => Signal(key, signal, cancellationToken));

    // A failed write operation fails every later operation and save in this context lease.
    private async Task<WorkflowSnapshot<TState>> Latched(
        Func<Task<WorkflowSnapshot<TState>>> operation
    )
    {
        var scope = WorkflowScope.For(database);
        try
        {
            return await operation();
        }
        catch
        {
            scope.Fail();
            throw;
        }
    }

    private async Task<WorkflowSnapshot<TState>> Start(
        WorkflowKey key,
        TStart input,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(input);

        var scope = RequireWrite(key);
        var initialInput = JsonSerializer.SerializeToElement(input, definition.Json);
        // Untracked: a row that matches only under the database's collation stays out of the
        // context, so inserting this key fails at save as any reused identity does.
        var row = await Find(key, tracked: false, cancellationToken);
        if (row is not null)
        {
            ValidateLoaded(row);
            if (!JsonElement.DeepEquals(row.InitialInput, initialInput))
                throw new InvalidOperationException(
                    "A workflow identity cannot be restarted with different input."
                );

            return Snapshot(row);
        }

        row = WorkflowInstanceRecord.Create(
            definition.WorkflowType,
            key,
            definition.DefinitionVersion,
            initialInput
        );
        var context = new WorkflowContext(key, Guid.NewGuid(), null);
        // Initial methods may create random business identities: invoke only after checking retained input.
        var turn = definition.Start(context, input);
        return await ApplyAsync(scope, row, context, turn, [], isNew: true, cancellationToken);
    }

    private async Task<WorkflowSnapshot<TState>> HandleReply(
        WorkflowKey key,
        IncomingMessage reply,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(reply);

        var scope = RequireWrite(key);
        if (
            reply.TenantKey != key.TenantKey
            || reply.CorrelationId != key.Id.ToString("D")
            || !Guid.TryParseExact(reply.CausationId, "D", out var requestedId)
            || requestedId == Guid.Empty
        )
            throw new InvalidDataException(
                "Reply tenant, correlation or causation does not match the workflow."
            );

        var row = await Load(key, cancellationToken);
        var operations = ReadOperations(row);
        var operationIndex = operations.FindIndex(operation => operation.CommandId == requestedId);
        if (operationIndex < 0)
            throw new InvalidDataException("Reply has no requested workflow operation.");

        var operation = operations[operationIndex];
        if (operation.Outcome is not null)
        {
            if (!operation.Outcome.Matches(reply))
                throw new InvalidDataException("Reply conflicts with a retained outcome.");

            return Snapshot(row);
        }

        if (
            row.Status != WorkflowStatus.Waiting
            || row.PendingCommandId != requestedId
            || row.ContinuationName != operation.ContinuationName
        )
            throw new InvalidDataException("Reply is not for the pending operation.");

        if (
            !definition.Replies.TryGetValue(operation.ContinuationName, out var binding)
            || binding.MessageName != reply.MessageName
            || binding.SchemaVersion != reply.SchemaVersion
        )
            throw new InvalidDataException("Reply does not match the bound wire contract.");

        var context = new WorkflowContext(key, Guid.NewGuid(), reply.MessageId);
        var candidate = Restore(row.State);
        var turn = binding.Invoke(context, candidate, reply.Payload);
        operations[operationIndex] = operation with
        {
            Outcome = new(reply.ProducerKey, reply.MessageName, reply.SchemaVersion, reply.Payload),
        };
        return await ApplyAsync(
            scope,
            row,
            context,
            turn,
            operations,
            isNew: false,
            cancellationToken
        );
    }

    private async Task<WorkflowSnapshot<TState>> Signal<TSignal>(
        WorkflowKey key,
        TSignal signal,
        CancellationToken cancellationToken
    )
        where TSignal : class
    {
        ArgumentNullException.ThrowIfNull(signal);

        var scope = RequireWrite(key);
        var row = await Load(key, cancellationToken);
        if (
            row.Status != WorkflowStatus.AwaitingInput
            || row.ContinuationName is null
            || !definition.Signals.TryGetValue(row.ContinuationName, out var binding)
            || binding.SignalType != typeof(TSignal)
        )
            throw new InvalidOperationException(
                "This workflow is not waiting for the supplied signal."
            );

        var context = new WorkflowContext(key, Guid.NewGuid(), null);
        return await ApplyAsync(
            scope,
            row,
            context,
            binding.Invoke(context, Restore(row.State), signal),
            ReadOperations(row),
            isNew: false,
            cancellationToken
        );
    }

    /// <inheritdoc />
    public async Task<WorkflowSnapshot<TState>?> ReadAsync(
        WorkflowKey key,
        CancellationToken cancellationToken = default
    )
    {
        ValidateKey(key);

        var row = await Find(key, tracked: false, cancellationToken);
        if (row is null)
            return null;

        ValidateLoaded(row);
        return Snapshot(row);
    }

    private async Task<WorkflowSnapshot<TState>> ApplyAsync(
        WorkflowScope scope,
        WorkflowInstanceRecord row,
        WorkflowContext context,
        WorkflowTurn<TState> turn,
        List<WorkflowOperation> operations,
        bool isNew,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(turn);

        if (turn.Status == WorkflowStatus.Waiting)
        {
            var command = turn.Command!;
            if (
                !definition.Replies.ContainsKey(turn.ContinuationName!)
                || command.MessageId != context.CommandId
                || command.TenantKey != context.Key.TenantKey
                || command.CorrelationId != context.Key.Id.ToString("D")
            )
                throw new InvalidOperationException(
                    "A request must retain execution identity/tenant/correlation and name a reply binding."
                );

            operations.Add(
                new(command.MessageId, turn.ContinuationName!, command.MessageName, null)
            );
        }
        else if (
            turn.Status == WorkflowStatus.AwaitingInput
            && !definition.Signals.ContainsKey(turn.ContinuationName!)
        )
            throw new InvalidOperationException(
                "An input pause must name a registered signal binding."
            );

        // Serialize and restore before touching tracked state. Bad serializers/required fields leave no proposal.
        var state = JsonSerializer.SerializeToElement(turn.State, definition.Json);
        var detachedState = Restore(state);
        var ledger = JsonSerializer.SerializeToElement(operations, WorkflowLedger.Json);
        if (row.Version == long.MaxValue)
            throw new InvalidDataException("Workflow version is exhausted.");

        // The request is inserted at once on the context's transaction; the caller's save then
        // writes the process row, and the caller commits both.
        if (turn.Command is not null)
            await outbox.EnqueueAsync(
                database.Database.CurrentTransaction!.GetDbTransaction(),
                turn.Command,
                cancellationToken
            );

        row.Advance(turn.Status, turn.ContinuationName, turn.Command?.MessageId, state, ledger);
        if (isNew)
            database.Add(row);

        scope.Record(database, row);
        return new(
            context.Key,
            row.DefinitionVersion,
            row.Version,
            row.Status,
            row.ContinuationName,
            row.PendingCommandId,
            detachedState
        );
    }

    // Pins the context lease's native transaction on its first workflow operation.
    private WorkflowScope RequireWrite(WorkflowKey key)
    {
        ValidateKey(key);
        var scope = WorkflowScope.For(database);
        scope.RequireTransaction();
        database.ChangeTracker.DetectChanges();
        var tracked = database
            .ChangeTracker.Entries<WorkflowInstanceRecord>()
            .SingleOrDefault(entry =>
                entry.Entity.WorkflowType == definition.WorkflowType && entry.Entity.Id == key.Id
            );
        if (
            tracked is not null
            && (
                tracked.State != EntityState.Unchanged
                || tracked.Entity.TenantKey != key.TenantKey
                || scope.Proposed(tracked.Entity)
            )
        )
            throw new InvalidOperationException(
                "Discard the scope after a proposal; a changed or reused workflow cannot execute another turn."
            );

        return scope;
    }

    // A database collation may match a type or tenant that differs in case or trailing spaces
    // (SQL Server's default does); only an ordinal match is this workflow's process.
    private async Task<WorkflowInstanceRecord?> Find(
        WorkflowKey key,
        bool tracked,
        CancellationToken cancellationToken
    )
    {
        var query = database
            .Set<WorkflowInstanceRecord>()
            .Where(row =>
                row.WorkflowType == definition.WorkflowType
                && row.Id == key.Id
                && row.TenantKey == key.TenantKey
            );
        var row = await (tracked ? query : query.AsNoTracking()).SingleOrDefaultAsync(
            cancellationToken
        );
        return
            row is not null
            && string.Equals(row.WorkflowType, definition.WorkflowType, StringComparison.Ordinal)
            && string.Equals(row.TenantKey, key.TenantKey, StringComparison.Ordinal)
            ? row
            : null;
    }

    private async Task<WorkflowInstanceRecord> Load(
        WorkflowKey key,
        CancellationToken cancellationToken
    )
    {
        var row = await Find(key, tracked: true, cancellationToken)
            ?? throw new InvalidDataException("No workflow exists for this admitted key.");
        ValidateLoaded(row);
        return row;
    }

    private void ValidateLoaded(WorkflowInstanceRecord row)
    {
        if (
            row.DefinitionVersion != definition.DefinitionVersion
            || row.Version < 1
            || !Enum.IsDefined(row.Status)
            || (
                row.Status == WorkflowStatus.Waiting
                && (
                    row.PendingCommandId is null
                    || row.PendingCommandId == Guid.Empty
                    || row.ContinuationName is null
                )
            )
            || (row.Status != WorkflowStatus.Waiting && row.PendingCommandId is not null)
            || (row.Status == WorkflowStatus.Completed && row.ContinuationName is not null)
            || (row.Status == WorkflowStatus.AwaitingInput && row.ContinuationName is null)
        )
            throw new InvalidDataException(
                "Stored workflow lifecycle or definition version is incompatible."
            );
    }

    private static List<WorkflowOperation> ReadOperations(WorkflowInstanceRecord row) =>
        row.Operations.Deserialize<List<WorkflowOperation>>(WorkflowLedger.Json)
        ?? throw new InvalidDataException("Workflow operation ledger must not be null.");

    private TState Restore(JsonElement state) =>
        state.Deserialize<TState>(definition.Json)
        ?? throw new JsonException("Workflow state must not be null.");

    private WorkflowSnapshot<TState> Snapshot(WorkflowInstanceRecord row) =>
        new(
            new(row.Id, row.TenantKey),
            row.DefinitionVersion,
            row.Version,
            row.Status,
            row.ContinuationName,
            row.PendingCommandId,
            Restore(row.State)
        );

    private static void ValidateKey(WorkflowKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentOutOfRangeException.ThrowIfEqual(key.Id, Guid.Empty);
        if (key.TenantKey is not null)
            ArgumentException.ThrowIfNullOrWhiteSpace(key.TenantKey);
    }

    private static void RequireMapping(DbContext database)
    {
        var entity = database
            .GetService<IDesignTimeModel>()
            .Model.FindEntityType(typeof(WorkflowInstanceRecord));
        if (entity?.GetTableName() is not { } table || entity.GetSchema() is not { } schema)
            throw new InvalidOperationException(
                "ConfigureWorkflows must map the provided workflow record."
            );

        // ConfigureWorkflows takes the JSON column type, so the check reads it from the input
        // column and holds the state and ledger columns to the same type. A missing type fails
        // the check as a changed mapping.
        var json = entity.FindProperty(nameof(WorkflowInstanceRecord.InitialInput))?.GetColumnType()
            ?? "";
        ProvidedTable.RequireMapping<WorkflowInstanceRecord>(
            database,
            nameof(WorkflowModelBuilderExtensions.ConfigureWorkflows),
            model => model.ConfigureWorkflows(schema, table, json),
            nameof(WorkflowInstanceRecord.TenantKey)
        );
    }
}
