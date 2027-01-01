using System.Data.Common;

namespace Gloaming.Messaging;

/// <summary>Starts, continues and reads the workflows of one definition, running at most one of its
/// handlers per call.</summary>
/// <remarks>
/// <para>
/// A turn writes the workflow row and its request at once on the caller's open transaction and never
/// commits, so its result is provisional until the caller commits. Commit only when every write in
/// the transaction succeeded; when an operation throws, roll the transaction back. An EF caller
/// begins the transaction through its context and passes <c>GetDbTransaction()</c>; the workflow
/// needs no <c>SaveChanges</c>.
/// </para>
/// <para>
/// A start, reply or signal waits while another transaction has an open turn of the same workflow,
/// its start included, and then answers as a later call does. Only a start that is refused itself,
/// or whose handler throws, can end otherwise, as <see cref="StartAsync"/> describes. Each of the
/// three requires a ReadCommitted transaction on PostgreSQL and SQL Server and throws
/// <see cref="InvalidOperationException"/> for any other, for an ended transaction, and beside an
/// ambient <c>System.Transactions</c> transaction.
/// </para>
/// </remarks>
/// <typeparam name="TStart">The input that starts a workflow.</typeparam>
/// <typeparam name="TState">The consumer's state.</typeparam>
public interface IWorkflow<TStart, TState>
    where TStart : class
    where TState : class
{
    /// <summary>Starts a workflow once.</summary>
    /// <remarks>A repeated start with equal input returns the current progress and writes nothing.
    /// When two equal starts compete, the start handler can run for both; only the stored one's
    /// request is sent. A start whose own handler throws, or whose turn is refused, throws even
    /// when another start is storing the workflow; repeated with equal input after that one commits,
    /// it returns the progress. After <see cref="IWorkflowRetention{TStore}"/> deleted the completed
    /// workflow, a start with the same key runs it again. When this throws, roll the transaction
    /// back: the row can already be written, and a commit would store the workflow without its
    /// request.</remarks>
    /// <param name="transaction">The caller's open transaction.</param>
    /// <param name="key">The new workflow's identity.</param>
    /// <param name="input">The start input, stored to compare with repeated starts.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The progress after the start, or the current progress of a repeated one.</returns>
    /// <exception cref="OperationCanceledException">The token was cancelled before the operation
    /// completed. What the driver threw because of it is the inner exception, and so is what the
    /// module's outbox ended with after the cancellation, when that was a cancellation of another
    /// token or had a <see cref="DbException"/> in its chain. Roll the transaction back: the
    /// workflow can already be written in it, without its request. SQLite doesn't interrupt a wait
    /// for a lock: there the call ends only when the lock is released or the command timeout
    /// passes.</exception>
    /// <exception cref="InvalidOperationException">The workflow exists with other input, its ID is
    /// used under another tenant or the login cannot see its row, or the start handler returned
    /// null or an invalid turn. Also when the transaction is refused, as the type's remarks
    /// describe.</exception>
    /// <exception cref="InvalidDataException">The workflow exists and its stored definition version
    /// is another one, or its stored input, state or pending request ID can no longer be read; the
    /// inner exception can then quote a fragment of the stored value.</exception>
    /// <exception cref="System.Text.Json.JsonException">The input or the state that the start
    /// handler returned breaks the rule of <see cref="Gloaming.Json.JsonAdmission.Admit"/>, or
    /// can't be written with the definition's JSON options; the state must also be read back with
    /// them. Also when the request's payload is longer than the outbox's budget.</exception>
    Task<WorkflowSnapshot<TState>> StartAsync(
        DbTransaction transaction,
        WorkflowKey key,
        TStart input,
        CancellationToken cancellationToken = default
    );

    /// <summary>Matches a reply to the request it answers and runs the saved continuation.</summary>
    /// <remarks>A reply equal to one already handled returns the current progress and writes
    /// nothing. When this throws, roll the transaction back: the row can already be written, and a
    /// commit would store the workflow without its request.</remarks>
    /// <param name="transaction">The caller's open transaction, in an inbox handler the
    /// delivery's.</param>
    /// <param name="key">The workflow's identity.</param>
    /// <param name="reply">The received reply.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The progress after the turn.</returns>
    /// <exception cref="OperationCanceledException">The token was cancelled before the operation
    /// completed. What the driver threw because of it is the inner exception, and so is what the
    /// module's outbox ended with after the cancellation, when that was a cancellation of another
    /// token or had a <see cref="DbException"/> in its chain. Roll the transaction back: the
    /// workflow can already be written in it, without its request. SQLite doesn't interrupt a wait
    /// for a lock: there the call ends only when the lock is released or the command timeout
    /// passes.</exception>
    /// <exception cref="InvalidDataException">The stored definition version is another one, the
    /// reply doesn't match the pending request, doesn't fit its bound type or conflicts with a
    /// stored outcome, or the stored state, operation ledger or pending request ID can no longer be
    /// read; the inner exception can then quote a fragment of the payload or stored
    /// value.</exception>
    /// <exception cref="InvalidOperationException">No workflow exists for the key, or the
    /// continuation returned null or an invalid turn. Also when the transaction is refused, as the
    /// type's remarks describe.</exception>
    /// <exception cref="System.Data.DBConcurrencyException">The turn's own transaction changed the
    /// row while the continuation ran.</exception>
    /// <exception cref="System.Text.Json.JsonException">The state that the continuation returned
    /// breaks the rule of <see cref="Gloaming.Json.JsonAdmission.Admit"/>, or can't be written and
    /// read back with the definition's JSON options. Also when the request's payload is longer than
    /// the outbox's budget.</exception>
    Task<WorkflowSnapshot<TState>> HandleReplyAsync(
        DbTransaction transaction,
        WorkflowKey key,
        IncomingMessage reply,
        CancellationToken cancellationToken = default
    );

    /// <summary>Runs the signal binding a paused workflow waits at.</summary>
    /// <remarks>Signals have no identity, so a repeated signal is not recognized; the caller owns
    /// checking and authorizing it. When this throws, roll the transaction back: the row can
    /// already be written, and a commit would store the workflow without its request.</remarks>
    /// <typeparam name="TSignal">The bound signal type.</typeparam>
    /// <param name="transaction">The caller's open transaction.</param>
    /// <param name="key">The workflow's identity.</param>
    /// <param name="signal">The signal, which the caller has checked and authorized.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The progress after the turn.</returns>
    /// <exception cref="OperationCanceledException">The token was cancelled before the operation
    /// completed. What the driver threw because of it is the inner exception, and so is what the
    /// module's outbox ended with after the cancellation, when that was a cancellation of another
    /// token or had a <see cref="DbException"/> in its chain. Roll the transaction back: the
    /// workflow can already be written in it, without its request. SQLite doesn't interrupt a wait
    /// for a lock: there the call ends only when the lock is released or the command timeout
    /// passes.</exception>
    /// <exception cref="InvalidOperationException">No workflow exists for the key, it is not
    /// waiting for this signal, or the signal handler returned null or an invalid turn. Also when
    /// the transaction is refused, as the type's remarks describe.</exception>
    /// <exception cref="InvalidDataException">The stored definition version is another one, or the
    /// stored state, operation ledger or pending request ID can no longer be read; the inner
    /// exception can then quote a fragment of the stored value.</exception>
    /// <exception cref="System.Data.DBConcurrencyException">The turn's own transaction changed the
    /// row while the signal handler ran.</exception>
    /// <exception cref="System.Text.Json.JsonException">The state that the signal handler returned
    /// breaks the rule of <see cref="Gloaming.Json.JsonAdmission.Admit"/>, or can't be written and
    /// read back with the definition's JSON options. Also when the request's payload is longer than
    /// the outbox's budget.</exception>
    Task<WorkflowSnapshot<TState>> SignalAsync<TSignal>(
        DbTransaction transaction,
        WorkflowKey key,
        TSignal signal,
        CancellationToken cancellationToken = default
    )
        where TSignal : class;

    /// <summary>Reads the progress without running or writing anything.</summary>
    /// <remarks>Accepts any isolation. It takes a transaction because row-level security can read
    /// the tenant from a transaction-local setting, and a read without that setting finds
    /// nothing.</remarks>
    /// <param name="transaction">The caller's open transaction.</param>
    /// <param name="key">The workflow's identity.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The progress, or null when no workflow exists for the key.</returns>
    /// <exception cref="OperationCanceledException">The token was cancelled before the operation
    /// completed.</exception>
    /// <exception cref="InvalidOperationException">An ambient transaction is current or the
    /// transaction has ended.</exception>
    /// <exception cref="InvalidDataException">The stored definition version is another one, or the
    /// stored state or pending request ID can no longer be read; the inner exception can then quote
    /// a fragment of the stored value.</exception>
    Task<WorkflowSnapshot<TState>?> ReadAsync(
        DbTransaction transaction,
        WorkflowKey key,
        CancellationToken cancellationToken = default
    );
}
