using System.Data.Common;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Messaging.EntityFrameworkCore;

/// <summary>The outbox connection source for a store keyed by its scoped context.</summary>
/// <remarks>
/// Each call opens the context's closed connection with
/// <see cref="EfMessagingDbContextExtensions.OpenDispatchConnectionAsync(DbContext, CancellationToken)"/>, so EF's
/// connection interceptors run; the scope closes the connection when it disposes the context.
/// Register it with
/// <see cref="EfMessagingServiceCollectionExtensions.AddEfOutboxConnectionSource{TContext}"/>.
/// </remarks>
/// <typeparam name="TContext">The scoped context, which is also the store key.</typeparam>
public sealed class EfOutboxConnectionSource<TContext> : IOutboxConnectionSource<TContext>
    where TContext : DbContext
{
    private readonly TContext database;

    /// <summary>Binds the source to the attempt scope's context.</summary>
    /// <param name="database">The context whose connection each call opens.</param>
    public EfOutboxConnectionSource(TContext database)
    {
        ArgumentNullException.ThrowIfNull(database);
        this.database = database;
    }

    /// <inheritdoc />
    /// <exception cref="InvalidOperationException">The connection is not closed, as it is while the
    /// context has a transaction.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled before the connection was
    /// open, as <see cref="EfMessagingDbContextExtensions.OpenDispatchConnectionAsync(DbContext, CancellationToken)"/>
    /// reports it.</exception>
    public Task<DbConnection> OpenAsync(CancellationToken cancellationToken) =>
        database.OpenDispatchConnectionAsync(cancellationToken);
}
