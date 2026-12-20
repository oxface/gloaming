using System.Data.Common;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Messaging.EntityFrameworkCore;

/// <summary>The outbox connection source for a store keyed by its scoped context.</summary>
/// <remarks>
/// Each call opens the context's closed connection with
/// <see cref="EfMessaging.OpenDispatchConnectionAsync(DbContext, CancellationToken)"/>, so EF's
/// connection interceptors run; the scope closes the connection when it disposes the context.
/// Register it scoped for the context:
/// <c>services.AddScoped&lt;IOutboxConnectionSource&lt;TContext&gt;, EfOutboxConnectionSource&lt;TContext&gt;&gt;()</c>.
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
    /// <exception cref="InvalidOperationException">The connection is already open, or a context,
    /// enlisted or ambient transaction exists.</exception>
    public Task<DbConnection> OpenAsync(CancellationToken cancellationToken) =>
        database.OpenDispatchConnectionAsync(cancellationToken);
}
