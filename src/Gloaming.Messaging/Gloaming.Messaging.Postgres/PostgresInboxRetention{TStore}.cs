using System.Data.Common;

namespace Gloaming.Messaging.Postgres;

/// <summary>PostgreSQL retention of one inbox table.</summary>
/// <remarks>
/// Calls <see cref="PostgresInboxRetention.DeleteProcessedBatchAsync"/> with its table, so that the calling code names
/// neither the table nor the database. Construct it directly or register it with
/// <see cref="PostgresInboxServiceCollectionExtensions.AddPostgresInboxRetention{TStore}"/>.
/// </remarks>
/// <typeparam name="TStore">The key naming the module's inbox registration.</typeparam>
public sealed class PostgresInboxRetention<TStore> : IInboxRetention<TStore>
{
    private readonly StorageTable _table;

    /// <summary>Binds the operation to one inbox table without opening a connection.</summary>
    /// <param name="table">The inbox table.</param>
    /// <exception cref="ArgumentException">A name is longer than 63 UTF-8 bytes.</exception>
    public PostgresInboxRetention(StorageTable table)
    {
        // Quoting checks the names.
        PostgresSql.Quote(table);
        _table = table;
    }

    /// <inheritdoc />
    public Task<int> DeleteProcessedBatchAsync(
        DbTransaction transaction,
        string subscriptionKey,
        string producerKey,
        DateTimeOffset processedBefore,
        int batchSize,
        CancellationToken cancellationToken = default
    ) =>
        PostgresInboxRetention.DeleteProcessedBatchAsync(
            transaction,
            _table,
            subscriptionKey,
            producerKey,
            processedBefore,
            batchSize,
            cancellationToken
        );
}
