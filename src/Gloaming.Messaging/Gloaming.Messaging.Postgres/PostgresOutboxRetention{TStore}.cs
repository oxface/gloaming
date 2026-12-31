using System.Data.Common;

namespace Gloaming.Messaging.Postgres;

/// <summary>PostgreSQL retention of one outbox table.</summary>
/// <remarks>
/// Calls <see cref="PostgresOutboxRetention.DeleteDispatchedBatchAsync"/> with its table, so that the calling code names
/// neither the table nor the database. Construct it directly or register it with
/// <see cref="PostgresOutboxServiceCollectionExtensions.AddPostgresOutboxRetention{TStore}"/>.
/// </remarks>
/// <typeparam name="TStore">The key naming the module's outbox registration.</typeparam>
public sealed class PostgresOutboxRetention<TStore> : IOutboxRetention<TStore>
{
    private readonly StorageTable _table;

    /// <summary>Binds the operation to one outbox table without opening a connection.</summary>
    /// <param name="table">The outbox table.</param>
    /// <exception cref="ArgumentException">A name is longer than 63 UTF-8 bytes.</exception>
    public PostgresOutboxRetention(StorageTable table)
    {
        // Quoting checks the names.
        PostgresSql.Quote(table);
        _table = table;
    }

    /// <inheritdoc />
    public Task<int> DeleteDispatchedBatchAsync(
        DbTransaction transaction,
        string routeKey,
        DateTimeOffset dispatchedBefore,
        int batchSize,
        CancellationToken cancellationToken = default
    ) =>
        PostgresOutboxRetention.DeleteDispatchedBatchAsync(
            transaction,
            _table,
            routeKey,
            dispatchedBefore,
            batchSize,
            cancellationToken
        );
}
