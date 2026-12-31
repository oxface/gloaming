using System.Data.Common;

namespace Gloaming.Messaging.Postgres;

/// <summary>PostgreSQL retention of one due-intent table.</summary>
/// <remarks>
/// Calls <see cref="PostgresDueIntentRetention.DeleteClosedBatchAsync"/> with its table, so that the calling code names
/// neither the table nor the database. Construct it directly or register it with
/// <see cref="PostgresDueIntentServiceCollectionExtensions.AddPostgresDueIntentRetention{TStore}"/>.
/// </remarks>
/// <typeparam name="TStore">The key naming the module's registration.</typeparam>
public sealed class PostgresDueIntentRetention<TStore> : IDueIntentRetention<TStore>
{
    private readonly StorageTable _table;

    /// <summary>Binds the operation to one due-intent table without opening a connection.</summary>
    /// <param name="table">The due-intent table.</param>
    /// <exception cref="ArgumentException">A name is longer than 63 UTF-8 bytes.</exception>
    public PostgresDueIntentRetention(StorageTable table)
    {
        // Quoting checks the names.
        PostgresSql.Quote(table);
        _table = table;
    }

    /// <inheritdoc />
    public Task<int> DeleteClosedBatchAsync(
        DbTransaction transaction,
        string scopeKey,
        DateTimeOffset closedBefore,
        int batchSize,
        CancellationToken cancellationToken = default
    ) =>
        PostgresDueIntentRetention.DeleteClosedBatchAsync(
            transaction,
            _table,
            scopeKey,
            closedBefore,
            batchSize,
            cancellationToken
        );
}
