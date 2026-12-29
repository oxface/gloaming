using System.Data;
using System.Data.Common;
using Gloaming.AdoNet.StorageAuthoring;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;

namespace Gloaming.EntityFrameworkCore.CapabilityAuthoring;

/// <summary>Checks the caller's transaction on a context, and puts another context in it, for work
/// that must commit or roll back with it, or read inside it.</summary>
/// <remarks>
/// EF keeps <see cref="DatabaseFacade.CurrentTransaction"/> after the ADO.NET transaction was
/// committed, rolled back or disposed underneath it, or its connection closed. A capability that
/// checks only that property goes on without a transaction.
/// </remarks>
public static class CallerTransaction
{
    /// <summary>Returns the context's current transaction while its ADO.NET transaction is
    /// open.</summary>
    /// <remarks>
    /// <para>Compare the result with a transaction kept from an earlier step to learn whether that
    /// one is still the caller's. The check runs no statement and requires no isolation
    /// level.</para>
    /// <para>
    /// A transaction that was ended and replaced by a new one counts as open where the driver
    /// reuses its transaction object, as Npgsql does. With pooling, the replacement can belong to
    /// another connection: the transaction was disposed and its connection closed, and another
    /// connection then took the same session and began one. A transaction that was ended with SQL
    /// text counts as open where the driver neither refuses its isolation level nor clears its
    /// connection, as Microsoft.Data.Sqlite does.
    /// </para>
    /// </remarks>
    /// <param name="database">The caller's context.</param>
    /// <returns>The transaction, or null when the context has none or it has ended.</returns>
    public static IDbContextTransaction? FindOpen(DbContext database)
    {
        ArgumentNullException.ThrowIfNull(database);

        if (
            database.Database.CurrentTransaction is not { } current
            || current is not IInfrastructure<DbTransaction> { Instance: { } native }
        )
            return null;

        return HasEnded(native) ? null : current;
    }

    /// <summary>Throws when the context's current transaction has ended, for work that may run
    /// without a transaction, such as a read.</summary>
    /// <remarks>
    /// Work that runs in no transaction is accepted, and so is work in an open one. An ended
    /// transaction that EF still holds is refused, because the caller believes that the work is in
    /// it. An ending that <see cref="FindOpen"/> cannot see is not seen here either. The check runs
    /// no statement and requires no isolation level.
    /// </remarks>
    /// <param name="database">The caller's context.</param>
    /// <param name="operation">What needs the check, as the subject of the message's sentence, such
    /// as <c>A history read</c>.</param>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="InvalidOperationException">The context's current transaction has
    /// ended.</exception>
    public static void RequireOpenOrNone(DbContext database, string operation)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(operation);

        if (database.Database.CurrentTransaction is not null && FindOpen(database) is null)
            throw new InvalidOperationException(
                $"{operation} requires the caller's transaction to be open, or none."
            );
    }

    /// <summary>Creates a context from a factory on the caller's connection, in the current
    /// transaction of the caller's context when it has one.</summary>
    /// <remarks>
    /// <para>
    /// A capability saves its rows through such a context, so that it saves nothing else that the
    /// caller's context tracks. The returned context is the capability's: add the rows, save it and
    /// dispose it. It does not own the connection.
    /// </para>
    /// <para>
    /// The member reads <see cref="DatabaseFacade.CurrentTransaction"/> once the context has been
    /// created and does not decide whether the work needs a transaction. Work that may run without
    /// one calls <see cref="RequireOpenOrNone"/> before its first statement. Work that requires one
    /// takes it from <see cref="FindOpen"/> and passes it to the overload that takes a transaction,
    /// so that it cannot be saved outside it.
    /// </para>
    /// <para>
    /// The factory must not pool its contexts: the caller's connection would stay on a context that
    /// goes back to the pool, and its next user would work on that connection.
    /// </para>
    /// </remarks>
    /// <typeparam name="TContext">The type of context that the factory creates.</typeparam>
    /// <param name="contexts">Creates the context.</param>
    /// <param name="database">The caller's context.</param>
    /// <param name="cancellationToken">The caller's token.</param>
    /// <returns>The new context.</returns>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="InvalidOperationException">The factory pools its contexts, the current
    /// transaction was ended underneath EF, or EF refuses the transaction, as while an ambient one
    /// is current. The new context is disposed.</exception>
    /// <exception cref="OperationCanceledException">The caller cancelled. A failure of the factory
    /// that does not report the cancellation is thrown as it is.</exception>
    public static async Task<TContext> CreateContextAsync<TContext>(
        IDbContextFactory<TContext> contexts,
        DbContext database,
        CancellationToken cancellationToken = default
    )
        where TContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(contexts);
        ArgumentNullException.ThrowIfNull(database);

        return await CreateOnAsync(
            contexts,
            () =>
                (
                    database.Database.GetDbConnection(),
                    database.Database.CurrentTransaction?.GetDbTransaction()
                ),
            cancellationToken
        );
    }

    /// <summary>Creates a context from a factory on a transaction's connection, in that
    /// transaction.</summary>
    /// <remarks>
    /// For work that requires a transaction and found it earlier: the context is in that one, also
    /// when the caller's context has none by now. The returned context is the capability's: add the
    /// rows, save it and dispose it. It does not own the connection. The factory must not pool its
    /// contexts, because a pool would hand the caller's connection to the context's next user.
    /// </remarks>
    /// <typeparam name="TContext">The type of context that the factory creates.</typeparam>
    /// <param name="contexts">Creates the context.</param>
    /// <param name="transaction">The caller's open transaction.</param>
    /// <param name="cancellationToken">The caller's token.</param>
    /// <returns>The new context.</returns>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="InvalidOperationException">The transaction has ended, an ambient
    /// transaction is current, or the factory pools its contexts. A context that was created is
    /// disposed.</exception>
    /// <exception cref="OperationCanceledException">The caller cancelled. A failure of the factory
    /// that does not report the cancellation is thrown as it is.</exception>
    public static async Task<TContext> CreateContextAsync<TContext>(
        IDbContextFactory<TContext> contexts,
        DbTransaction transaction,
        CancellationToken cancellationToken = default
    )
        where TContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(contexts);
        RequireNotEnded(transaction, "Creating a context in a transaction");

        // The driver can clear it when the transaction ends, so read it before the factory runs.
        var connection = transaction.Connection!;
        return await CreateOnAsync(contexts, () => (connection, transaction), cancellationToken);
    }

    /// <summary>Puts a context that already exists on a transaction's connection, in that
    /// transaction.</summary>
    /// <remarks>
    /// <para>
    /// For a context that something else created, such as the one of a dependency injection scope.
    /// Call it before the context first uses its database. The member saves and disposes nothing:
    /// whoever created the context still does both, and the context does not own the connection.
    /// </para>
    /// <para>
    /// EF moves a context from a connection that the application opened without an error, and
    /// what ran on that connection is lost to the context. So a context whose own connection is not
    /// closed is refused, unless that connection is the transaction's. That refuses a context in
    /// another transaction too. One that is in the given transaction already stays in it.
    /// </para>
    /// <para>
    /// The transaction is checked before the context is moved and again after the join, because
    /// EF accepts a completed transaction that keeps its connection, as Npgsql's does. An ending
    /// that <see cref="FindOpen"/> cannot see is not seen here either.
    /// </para>
    /// <para>
    /// A join that fails after the context was moved, as when an interceptor refuses it, the
    /// transaction ends meanwhile or the caller cancels, leaves the context on the transaction's
    /// connection. Dispose the context then.
    /// </para>
    /// </remarks>
    /// <param name="context">The context that joins.</param>
    /// <param name="transaction">The caller's open transaction.</param>
    /// <param name="cancellationToken">The caller's token.</param>
    /// <returns>A task that completes when the context is in the transaction.</returns>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="InvalidOperationException">The transaction has ended, an ambient
    /// transaction is current, the context is pooled or has an open connection of its own, or EF or
    /// an interceptor refuses the transaction.</exception>
    /// <exception cref="OperationCanceledException">The caller cancelled.</exception>
    public static async Task JoinAsync(
        DbContext context,
        DbTransaction transaction,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(context);
        RequireNotEnded(transaction, "Joining a context to a transaction");
        RequireUnpooled(context);

        var connection = transaction.Connection!;
        var own = context.Database.GetDbConnection();
        if (!ReferenceEquals(own, connection) && own.State != ConnectionState.Closed)
            throw new InvalidOperationException(
                "Joining a context to a transaction requires a context whose own connection is closed."
            );

        await UseAsync(context, connection, transaction, cancellationToken);
    }

    /// <summary>Throws when a context is pooled, and so must not be put on a caller's
    /// connection.</summary>
    /// <remarks>
    /// A context that goes back to a pool keeps the connection, and the pool's next user would work
    /// on it. The members that create or join a context call this; call it on its own to refuse the
    /// registration before there is a transaction, as when a worker starts.
    /// </remarks>
    /// <param name="context">A context as the application's registration creates it.</param>
    /// <exception cref="ArgumentNullException"><paramref name="context"/> is null.</exception>
    /// <exception cref="InvalidOperationException">The context comes from a pool.</exception>
    public static void RequireUnpooled(DbContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (context.ContextId.Lease != 0)
            throw new InvalidOperationException(
                "Work on the caller's connection requires a context without pooling. "
                    + "Register the context or its factory without pooling."
            );
    }

    private static void RequireNotEnded(DbTransaction transaction, string operation)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        // First, because a driver can refuse even the connection of a disposed transaction.
        if (HasEnded(transaction))
            throw new InvalidOperationException(
                $"{operation} requires the caller's open transaction."
            );

        // What is left to refuse is an ambient transaction.
        DriverTransaction.RequireOpen(transaction, operation);
    }

    // Reading the isolation level is the probe, whatever the level is: a driver that keeps the
    // connection of an ended transaction refuses it with InvalidOperationException, or with
    // ObjectDisposedException, which derives from it. The others return no connection.
    private static bool HasEnded(DbTransaction transaction)
    {
        try
        {
            _ = transaction.IsolationLevel;

            return transaction.Connection is null;
        }
        catch (InvalidOperationException)
        {
            return true;
        }
    }

    // The caller's connection and transaction are read after the factory has run.
    private static async Task<TContext> CreateOnAsync<TContext>(
        IDbContextFactory<TContext> contexts,
        Func<(DbConnection Connection, DbTransaction? Transaction)> caller,
        CancellationToken cancellationToken
    )
        where TContext : DbContext
    {
        var context = await DatabaseCancellation.AwaitAndTranslateAsync(
            CreateAsync(),
            cancellationToken
        );
        try
        {
            var (connection, transaction) = caller();
            RequireUnpooled(context);
            await UseAsync(context, connection, transaction, cancellationToken);
        }
        catch
        {
            await context.DisposeAsync();
            throw;
        }

        return context;

        // The factory can throw before it returns its task.
        async Task<TContext> CreateAsync() =>
            await contexts.CreateDbContextAsync(cancellationToken);
    }

    private static async Task UseAsync(
        DbContext context,
        DbConnection connection,
        DbTransaction? transaction,
        CancellationToken cancellationToken
    )
    {
        context.Database.SetDbConnection(connection);
        if (transaction is null)
            return;

        await CallerCancellation.AwaitAndTranslateAsync(
            context.Database.UseTransactionAsync(transaction, cancellationToken),
            cancellationToken
        );

        // The application's code, such as a factory or an interceptor, can have ended the
        // transaction by now. Npgsql keeps the connection of a completed one and EF accepts it, so
        // without this check the context's first statement would be the one to fail.
        if (FindOpen(context) is null)
            throw new InvalidOperationException(
                "Joining a context to a transaction requires the caller's open transaction."
            );
    }
}
