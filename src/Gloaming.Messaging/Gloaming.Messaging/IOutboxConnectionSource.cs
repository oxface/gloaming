using System.Data.Common;

namespace Gloaming.Messaging;

/// <summary>Opens the connection one outbox dispatch call runs on.</summary>
/// <remarks>
/// The optional Hosting worker resolves the source in each attempt's scope and passes the
/// connection it opens to <see cref="IOutboxDispatcher{TStore}.DispatchNextAsync"/>. The source
/// keeps ownership of the connection: neither the worker nor the dispatcher closes it, so the
/// scope's disposal must, for example through a scoped EF context or a scoped connection. The EF
/// adapter's <c>EfOutboxConnectionSource&lt;TContext&gt;</c> opens a scoped context's
/// connection.
/// </remarks>
/// <typeparam name="TStore">The key naming the module's outbox registration.</typeparam>
public interface IOutboxConnectionSource<TStore>
{
    /// <summary>Opens the connection for one dispatch call.</summary>
    /// <param name="cancellationToken">Cancels the open.</param>
    /// <returns>An open connection with no transaction on it.</returns>
    Task<DbConnection> OpenAsync(CancellationToken cancellationToken);
}
