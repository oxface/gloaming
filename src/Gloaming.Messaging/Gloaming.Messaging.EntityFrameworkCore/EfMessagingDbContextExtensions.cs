using System.Data;
using System.Data.Common;
using Gloaming.EntityFrameworkCore.CapabilityAuthoring;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Messaging.EntityFrameworkCore;

/// <summary>Opens a context's connection for the storage-neutral outbox dispatcher.</summary>
/// <remarks>
/// Enqueue, intake, dead-letter operations and the processing step take the caller's transaction: an EF
/// caller begins it through the context, so EF transaction interceptors run, and passes
/// <c>GetDbTransaction()</c>. The dispatcher begins its own transactions on an open connection; open it
/// with <see cref="OpenDispatchConnectionAsync(DbContext, CancellationToken)"/>. For the optional
/// Hosting workers, register <see cref="EfOutboxConnectionSource{TContext}"/> and
/// <see cref="EfInboxTransactionSource{TContext}"/>.
/// </remarks>
public static class EfMessagingDbContextExtensions
{
    /// <summary>Opens the context's closed connection through EF for one outbox dispatch call.</summary>
    /// <remarks>
    /// Opening through the context runs EF's connection interceptors, such as <c>UseRls</c> tenant setup
    /// under connection scope, before the dispatcher sends anything. The dispatcher then begins its
    /// transactions on the connection with ADO.NET, so EF's transaction interceptors don't run for them.
    /// The connection stays open until the context closes or is disposed. The dispatcher refuses it
    /// beside an ambient transaction.
    /// </remarks>
    /// <param name="database">A context whose connection is closed.</param>
    /// <param name="cancellationToken">Cancels the open.</param>
    /// <returns>The context's ADO.NET connection, open.</returns>
    /// <exception cref="InvalidOperationException">The connection is not closed, as it is while the
    /// context has a transaction.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled before the connection was
    /// open. The exception of EF or the driver, if there was one, is the inner exception. Npgsql doesn't
    /// interrupt a wait for a server that accepted the connection and doesn't answer: there the call
    /// ends only when the connection timeout passes.</exception>
    public static async Task<DbConnection> OpenDispatchConnectionAsync(
        this DbContext database,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(database);

        var connection = database.Database.GetDbConnection();
        if (connection.State != ConnectionState.Closed)
            throw new InvalidOperationException(
                "Dispatch opens the context's closed connection; use a context whose connection is closed."
            );

        return await CallerCancellation.AwaitAndTranslateAsync(OpenAsync(), cancellationToken);

        async Task<DbConnection> OpenAsync()
        {
            await database.Database.OpenConnectionAsync(cancellationToken);
            return connection;
        }
    }
}
