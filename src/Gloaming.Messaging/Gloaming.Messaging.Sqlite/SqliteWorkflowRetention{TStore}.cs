using System.Data.Common;

namespace Gloaming.Messaging.Sqlite;

/// <summary>SQLite retention of one workflow table.</summary>
/// <remarks>
/// Calls <see cref="SqliteWorkflowRetention.DeleteCompletedBatchAsync"/> with its table, so that the calling code names
/// neither the table nor the database. Construct it directly or register it with
/// <see cref="SqliteWorkflowServiceCollectionExtensions.AddSqliteWorkflowRetention{TStore}"/>.
/// </remarks>
/// <typeparam name="TStore">The key naming the module's registration.</typeparam>
public sealed class SqliteWorkflowRetention<TStore> : IWorkflowRetention<TStore>
{
    private readonly StorageTable _table;

    /// <summary>Binds the operation to one workflow table without opening a connection.</summary>
    /// <param name="table">The workflow table.</param>
    public SqliteWorkflowRetention(StorageTable table)
    {
        // Quoting checks the names.
        SqliteSql.Quote(table);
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
        SqliteWorkflowRetention.DeleteCompletedBatchAsync(
            transaction,
            _table,
            workflowType,
            completedBefore,
            batchSize,
            cancellationToken
        );
}
