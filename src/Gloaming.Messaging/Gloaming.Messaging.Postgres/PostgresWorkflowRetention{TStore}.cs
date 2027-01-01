using System.Data.Common;

namespace Gloaming.Messaging.Postgres;

/// <summary>PostgreSQL retention of one workflow table.</summary>
/// <remarks>
/// Calls <see cref="PostgresWorkflowRetention.DeleteCompletedBatchAsync"/> with its table, so that the calling code names
/// neither the table nor the database. Construct it directly or register it with
/// <see cref="PostgresWorkflowServiceCollectionExtensions.AddPostgresWorkflowRetention{TStore}"/>.
/// </remarks>
/// <typeparam name="TStore">The key naming the module's registration.</typeparam>
public sealed class PostgresWorkflowRetention<TStore> : IWorkflowRetention<TStore>
{
    private readonly StorageTable _table;

    /// <summary>Binds the operation to one workflow table without opening a connection.</summary>
    /// <param name="table">The workflow table.</param>
    /// <exception cref="ArgumentException">A name is longer than 63 UTF-8 bytes.</exception>
    public PostgresWorkflowRetention(StorageTable table)
    {
        // Quoting checks the names.
        PostgresSql.Quote(table);
        _table = table;
    }

    /// <inheritdoc />
    public Task<int> DeleteCompletedBatchAsync(
        DbTransaction transaction,
        string workflowType,
        DateTimeOffset completedBefore,
        int batchSize,
        CancellationToken cancellationToken = default
    ) =>
        PostgresWorkflowRetention.DeleteCompletedBatchAsync(
            transaction,
            _table,
            workflowType,
            completedBefore,
            batchSize,
            cancellationToken
        );
}
