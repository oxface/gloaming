using System.Data;
using System.Data.Common;
using System.Text.Json;
using Gloaming.AdoNet.StorageAuthoring;
using Gloaming.Json;

namespace Gloaming.Messaging.StorageAuthoring;

/// <summary>Runs a definition's handlers over one workflow table, on the caller's
/// transaction.</summary>
/// <remarks>
/// <para>
/// A turn locks the workflow row, runs one handler, writes the row and then enqueues the request.
/// The object opens no connection, holds no transaction and keeps nothing between calls.
/// </para>
/// <para>
/// The rules for replies, turns and the stored operations are the same on every database and live
/// here. Gloaming's database packages derive this class with the statements of their database; it
/// is not a supported extension point, and its protected steps may change in any release together
/// with those packages.
/// </para>
/// </remarks>
/// <typeparam name="TStore">The key naming the module's outbox registration.</typeparam>
/// <typeparam name="TStart">The input that starts a workflow.</typeparam>
/// <typeparam name="TState">The consumer's state.</typeparam>
public abstract class Workflow<TStore, TStart, TState> : IWorkflow<TStart, TState>
    where TStart : class
    where TState : class
{
    private readonly IOutbox<TStore> _outbox;
    private readonly WorkflowDefinition<TStart, TState> _definition;

    /// <summary>Called by a database package's store; see the class remarks.</summary>
    /// <param name="outbox">The module's outbox, which stores each returned request.</param>
    /// <param name="definition">The definition whose handlers run.</param>
    protected Workflow(IOutbox<TStore> outbox, WorkflowDefinition<TStart, TState> definition)
    {
        ArgumentNullException.ThrowIfNull(outbox);
        ArgumentNullException.ThrowIfNull(definition);

        _outbox = outbox;
        _definition = definition;
    }

    /// <inheritdoc />
    public async Task<WorkflowSnapshot<TState>> StartAsync(
        DbTransaction transaction,
        WorkflowKey key,
        TStart input,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(input);
        Admit(transaction, key, cancellationToken);

        var initialInput = Serialize(input, "workflow input");
        var row = await LockAsync(transaction, key, cancellationToken);
        if (row is null)
        {
            // Start handlers may create random business identities: invoke only after checking the
            // stored input.
            var context = new WorkflowContext(key, Guid.NewGuid(), null);
            await GuardTransactionAsync(transaction, cancellationToken);
            var proposal = Propose(
                new(
                    _definition.WorkflowType,
                    key.Id,
                    key.TenantKey,
                    _definition.DefinitionVersion,
                    Version: 0,
                    WorkflowStatus.Waiting,
                    ContinuationName: null,
                    PendingCommandId: null,
                    initialInput.GetRawText(),
                    State: string.Empty,
                    Operations: string.Empty
                ),
                context,
                _definition.Start.Handle(context, input)
                    ?? throw new InvalidOperationException("The start handler must return a turn."),
                []
            );
            if (await TryInsertAsync(transaction, proposal.Row, cancellationToken))
                return await EnqueueAsync(transaction, proposal, cancellationToken);

            // Another start committed since the read, so this one answers as any later start does.
            row = await LockAsync(transaction, key, cancellationToken)
                ?? throw new InvalidOperationException(
                    "The workflow ID is in use under another tenant, or this login cannot see its row."
                );
        }

        if (!JsonElement.DeepEquals(WorkflowJson.ReadInput(row), initialInput))
            throw new InvalidOperationException(
                "A workflow identity cannot be restarted with different input."
            );

        return Snapshot(row);
    }

    /// <inheritdoc />
    public async Task<WorkflowSnapshot<TState>> HandleReplyAsync(
        DbTransaction transaction,
        WorkflowKey key,
        IncomingMessage reply,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(reply);
        Admit(transaction, key, cancellationToken);

        if (
            reply.TenantKey != key.TenantKey
            || reply.CorrelationId != key.Id.ToString("D")
            || !Guid.TryParseExact(reply.CausationId, "D", out var requestedId)
            || requestedId == Guid.Empty
        )
            throw new InvalidDataException(
                "Reply tenant, correlation or causation does not match the workflow."
            );

        var row = await LoadAsync(transaction, key, cancellationToken);
        var operations = WorkflowJson.ReadLedger(row);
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
            !_definition.Replies.TryGetValue(operation.ContinuationName, out var binding)
            || binding.MessageName != reply.MessageName
            || binding.SchemaVersion != reply.SchemaVersion
        )
            throw new InvalidDataException("Reply does not match the bound wire contract.");

        var context = new WorkflowContext(key, Guid.NewGuid(), reply.MessageId);
        await GuardTransactionAsync(transaction, cancellationToken);
        var turn = binding.Invoke(context, Restore(row), reply.Payload)
            ?? throw new InvalidOperationException(
                $"The reply handler of continuation '{operation.ContinuationName}' must return a turn."
            );
        operations[operationIndex] = operation with
        {
            Outcome = new(reply.ProducerKey, reply.MessageName, reply.SchemaVersion, reply.Payload),
        };
        return await UpdateAsync(
            transaction,
            Propose(row, context, turn, operations),
            cancellationToken
        );
    }

    /// <inheritdoc />
    public async Task<WorkflowSnapshot<TState>> SignalAsync<TSignal>(
        DbTransaction transaction,
        WorkflowKey key,
        TSignal signal,
        CancellationToken cancellationToken = default
    )
        where TSignal : class
    {
        ArgumentNullException.ThrowIfNull(signal);
        Admit(transaction, key, cancellationToken);

        var row = await LoadAsync(transaction, key, cancellationToken);
        if (
            row.Status != WorkflowStatus.AwaitingInput
            || row.ContinuationName is null
            || !_definition.Signals.TryGetValue(row.ContinuationName, out var binding)
            || binding.SignalType != typeof(TSignal)
        )
            throw new InvalidOperationException(
                "This workflow is not waiting for the supplied signal."
            );

        var context = new WorkflowContext(key, Guid.NewGuid(), null);
        await GuardTransactionAsync(transaction, cancellationToken);
        var turn = binding.Invoke(context, Restore(row), signal)
            ?? throw new InvalidOperationException(
                $"The signal handler of continuation '{row.ContinuationName}' must return a turn."
            );
        return await UpdateAsync(
            transaction,
            Propose(row, context, turn, WorkflowJson.ReadLedger(row)),
            cancellationToken
        );
    }

    /// <inheritdoc />
    public async Task<WorkflowSnapshot<TState>?> ReadAsync(
        DbTransaction transaction,
        WorkflowKey key,
        CancellationToken cancellationToken = default
    )
    {
        Admit(transaction, key, cancellationToken);

        var row = await FindAsync(transaction, key, forTurn: false, cancellationToken);
        return row is null ? null : Snapshot(row);
    }

    /// <summary>Reads one row by type, ID and tenant, where no tenant matches only no
    /// tenant.</summary>
    /// <remarks>Every operation reads the row before any other statement. Refuses first, before any
    /// statement, a transaction this database cannot do that with: an ended one, an ambient
    /// <c>System.Transactions</c> transaction beside it or, for a turn, an isolation the locking
    /// depends on. A read outside a turn accepts any isolation.</remarks>
    /// <param name="transaction">The caller's transaction.</param>
    /// <param name="workflowType">The definition's workflow type.</param>
    /// <param name="key">The workflow's identity.</param>
    /// <param name="forTurn">Whether to wait for another transaction's turn and then keep the row
    /// locked until this transaction ends.</param>
    /// <param name="cancellationToken">The caller's token.</param>
    /// <returns>The row, or null.</returns>
    /// <exception cref="InvalidOperationException">The transaction is refused.</exception>
    protected abstract Task<RetainedWorkflow?> FindAsync(
        DbTransaction transaction,
        string workflowType,
        WorkflowKey key,
        bool forTurn,
        CancellationToken cancellationToken
    );

    /// <summary>Waits for another transaction's open start of the workflow that the locking read
    /// could not see.</summary>
    /// <remarks>Called when a reply or signal found no row, never for a start. Returns false without
    /// a statement by default, which is enough where the locking read already waits for an open
    /// start. Any other store waits until no transaction has the start open, and leaves nothing
    /// behind that the end of the caller's transaction does not release.</remarks>
    /// <param name="transaction">The caller's transaction.</param>
    /// <param name="workflowType">The definition's workflow type.</param>
    /// <param name="key">The workflow's identity.</param>
    /// <param name="cancellationToken">The caller's token.</param>
    /// <returns>Whether the row can have appeared, so that the turn reads it once more.</returns>
    protected virtual Task<bool> WaitForOpenStartAsync(
        DbTransaction transaction,
        string workflowType,
        WorkflowKey key,
        CancellationToken cancellationToken
    ) => Task.FromResult(false);

    /// <summary>Lets the turn's write find out whether the handler that runs next left the caller's
    /// transaction in place.</summary>
    /// <remarks>Called after the locking read and just before a handler, never by a call that runs
    /// none, except one that cannot read the stored state or the reply's payload: that call throws
    /// after this step, and the caller rolls back. Does nothing by default, which is enough where
    /// the driver refuses an ended transaction from then on. Where the transaction can look open
    /// again, the store marks it here, and <see cref="TryInsertAsync"/> and
    /// <see cref="TryUpdateAsync"/> throw <see cref="InvalidOperationException"/> when the mark is
    /// gone.</remarks>
    /// <param name="transaction">The caller's transaction.</param>
    /// <param name="cancellationToken">The caller's token.</param>
    /// <returns>A task that completes when the store has made any mark it needs, so the handler may
    /// run.</returns>
    protected virtual Task GuardTransactionAsync(
        DbTransaction transaction,
        CancellationToken cancellationToken
    ) => Task.CompletedTask;

    /// <summary>Inserts the row unless its type and ID exist under any tenant, waiting for a
    /// transaction that has inserted them.</summary>
    /// <remarks>A row that is completed also gets the database's time as the time it
    /// completed.</remarks>
    /// <param name="transaction">The caller's transaction.</param>
    /// <param name="workflow">The new row.</param>
    /// <param name="cancellationToken">The caller's token.</param>
    /// <returns>Whether the row was inserted; a used identity raises no database error.</returns>
    protected abstract Task<bool> TryInsertAsync(
        DbTransaction transaction,
        RetainedWorkflow workflow,
        CancellationToken cancellationToken
    );

    /// <summary>Writes the values a turn changes, if the stored version is the one before the
    /// row's.</summary>
    /// <remarks>A row that is completed also gets the database's time as the time it
    /// completed.</remarks>
    /// <param name="transaction">The caller's transaction.</param>
    /// <param name="workflow">The row after the turn.</param>
    /// <param name="cancellationToken">The caller's token.</param>
    /// <returns>Whether the row was updated.</returns>
    protected abstract Task<bool> TryUpdateAsync(
        DbTransaction transaction,
        RetainedWorkflow workflow,
        CancellationToken cancellationToken
    );

    private static void Admit(
        DbTransaction transaction,
        WorkflowKey key,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(transaction);
        ArgumentNullException.ThrowIfNull(key);
        cancellationToken.ThrowIfCancellationRequested();
    }

    // The column collations already compare by code point. The ordinal comparison holds also for a
    // table whose columns a consumer declared differently.
    private async Task<RetainedWorkflow?> FindAsync(
        DbTransaction transaction,
        WorkflowKey key,
        bool forTurn,
        CancellationToken cancellationToken
    )
    {
        var row = await FindAsync(
            transaction,
            _definition.WorkflowType,
            key,
            forTurn,
            cancellationToken
        );
        if (
            row is null
            || !string.Equals(row.WorkflowType, _definition.WorkflowType, StringComparison.Ordinal)
            || !string.Equals(row.TenantKey, key.TenantKey, StringComparison.Ordinal)
        )
            return null;

        return row.DefinitionVersion == _definition.DefinitionVersion
            ? row
            : throw new InvalidDataException("Stored workflow definition version is incompatible.");
    }

    private Task<RetainedWorkflow?> LockAsync(
        DbTransaction transaction,
        WorkflowKey key,
        CancellationToken cancellationToken
    ) => FindAsync(transaction, key, forTurn: true, cancellationToken);

    private async Task<RetainedWorkflow> LoadAsync(
        DbTransaction transaction,
        WorkflowKey key,
        CancellationToken cancellationToken
    )
    {
        var row = await LockAsync(transaction, key, cancellationToken);
        if (
            row is null
            && await WaitForOpenStartAsync(
                transaction,
                _definition.WorkflowType,
                key,
                cancellationToken
            )
        )
            row = await LockAsync(transaction, key, cancellationToken);

        return row
            ?? throw new InvalidOperationException("No workflow exists for this admitted key.");
    }

    // Checks the returned instruction and serializes and admits everything before the first write, so
    // a bad instruction, serializer or value, or a request that the outbox refuses, writes nothing.
    private Proposal Propose(
        RetainedWorkflow row,
        WorkflowContext context,
        WorkflowTurn<TState> turn,
        List<WorkflowOperation> operations
    )
    {
        if (turn.Status == WorkflowStatus.Waiting)
        {
            var command = turn.Command!;
            if (
                !_definition.Replies.ContainsKey(turn.ContinuationName!)
                || command.MessageId != context.CommandId
                || command.TenantKey != context.Key.TenantKey
                || command.CorrelationId != context.Key.Id.ToString("D")
            )
                throw new InvalidOperationException(
                    "A request must retain execution identity/tenant/correlation and name a reply binding."
                );

            _outbox.Admit(command);

            operations.Add(
                new(command.MessageId, turn.ContinuationName!, command.MessageName, null)
            );
        }
        else if (
            turn.Status == WorkflowStatus.AwaitingInput
            && !_definition.Signals.ContainsKey(turn.ContinuationName!)
        )
            throw new InvalidOperationException(
                "An input pause must name a registered signal binding."
            );

        var state = Serialize(turn.State, "workflow state");
        return new(
            row with
            {
                Version = checked(row.Version + 1),
                Status = turn.Status,
                ContinuationName = turn.ContinuationName,
                PendingCommandId = turn.Command?.MessageId,
                State = state.GetRawText(),
                Operations = WorkflowJson.WriteLedger(operations),
            },
            Detach(state),
            turn.Command
        );
    }

    private async Task<WorkflowSnapshot<TState>> UpdateAsync(
        DbTransaction transaction,
        Proposal proposal,
        CancellationToken cancellationToken
    )
    {
        // The row has been locked since the turn read it, so only this transaction can have
        // changed it.
        if (!await TryUpdateAsync(transaction, proposal.Row, cancellationToken))
            throw new DBConcurrencyException(
                "The workflow row changed inside the turn's own transaction."
            );

        return await EnqueueAsync(transaction, proposal, cancellationToken);
    }

    // Runs only after the row is written: a start's insert decides whether its request is sent.
    private async Task<WorkflowSnapshot<TState>> EnqueueAsync(
        DbTransaction transaction,
        Proposal proposal,
        CancellationToken cancellationToken
    )
    {
        if (proposal.Request is { } request)
        {
            await DatabaseCancellation.AwaitAndTranslateAsync(
                EnqueueRequestAsync(),
                cancellationToken
            );

            // The outbox can be another store's, which can throw before it returns its task.
            async Task EnqueueRequestAsync() =>
                await _outbox.EnqueueAsync(transaction, request, cancellationToken);
        }

        return Snapshot(proposal.Row, proposal.State);
    }

    // The definition's options can write a value that a database or a later read refuses. Input and
    // state have no size budget.
    private JsonElement Serialize<TValue>(TValue value, string subject) =>
        JsonAdmission.Admit(JsonSerializer.SerializeToElement(value, _definition.Json), subject);

    private TState Restore(RetainedWorkflow row) =>
        WorkflowJson.ReadState<TState>(row, _definition.Json);

    // Detaches the state a handler proposed. It is not stored yet, so a failure is the serializer's
    // own and not corrupt data.
    private TState Detach(JsonElement proposed) =>
        proposed.Deserialize<TState>(_definition.Json)
        ?? throw new JsonException("Workflow state must not be null.");

    private WorkflowSnapshot<TState> Snapshot(RetainedWorkflow row) => Snapshot(row, Restore(row));

    private static WorkflowSnapshot<TState> Snapshot(RetainedWorkflow row, TState state) =>
        new(
            new(row.Id, row.TenantKey),
            row.DefinitionVersion,
            row.Version,
            row.Status,
            row.ContinuationName,
            row.PendingCommandId,
            state
        );

    // One turn's result before it is written; State is detached from what the handler returned.
    private sealed record Proposal(RetainedWorkflow Row, TState State, OutgoingMessage? Request);
}
