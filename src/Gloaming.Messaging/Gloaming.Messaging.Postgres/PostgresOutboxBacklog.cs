using System.Data.Common;

namespace Gloaming.Messaging.Postgres;

/// <summary>PostgreSQL backlog reads of one outbox table.</summary>
/// <remarks>
/// Calls <see cref="PostgresOutboxDiagnostics.ReadBacklogAsync"/> with its table, so that the calling code names
/// neither the table nor the database. Construct it directly or register it with
/// <see cref="PostgresOutboxServiceCollectionExtensions.AddPostgresOutboxBacklog{TStore}"/>.
/// </remarks>
/// <typeparam name="TStore">The key naming the module's outbox registration.</typeparam>
public sealed class PostgresOutboxBacklog<TStore> : IOutboxBacklog<TStore>
{
    private readonly StorageTable _table;

    /// <summary>Binds the operation to one outbox table without opening a connection.</summary>
    /// <param name="table">The outbox table.</param>
    /// <exception cref="ArgumentException">A name is longer than 63 UTF-8 bytes.</exception>
    public PostgresOutboxBacklog(StorageTable table)
    {
        // Quoting checks the names.
        PostgresSql.Quote(table);
        _table = table;
    }

    /// <inheritdoc />
    public Task<OutboxBacklogSnapshot> ReadBacklogAsync(
        DbTransaction transaction,
        string routeKey,
        CancellationToken cancellationToken = default
    ) =>
        PostgresOutboxDiagnostics.ReadBacklogAsync(
            transaction,
            _table,
            routeKey,
            cancellationToken
        );
}
