using System.Data.Common;

namespace Gloaming.Messaging.SqlServer;

/// <summary>SQL Server retention of one workflow table.</summary>
/// <remarks>
/// Calls <see cref="SqlServerWorkflowRetention.DeleteCompletedBatchAsync"/> with its table, so that the calling code names
/// neither the table nor the database. Construct it directly or register it with
/// <see cref="SqlServerWorkflowServiceCollectionExtensions.AddSqlServerWorkflowRetention{TStore}"/>.
/// </remarks>
/// <typeparam name="TStore">The key naming the module's registration.</typeparam>
public sealed class SqlServerWorkflowRetention<TStore> : IWorkflowRetention<TStore>
{
    private readonly StorageTable _table;

    /// <summary>Binds the operation to one workflow table without opening a connection.</summary>
    /// <param name="table">The workflow table.</param>
    /// <exception cref="ArgumentException">A name is longer than 128 UTF-16 code units.</exception>
    public SqlServerWorkflowRetention(StorageTable table)
    {
        // Quoting checks the names.
        SqlServerSql.Quote(table);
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
        SqlServerWorkflowRetention.DeleteCompletedBatchAsync(
            transaction,
            _table,
            workflowType,
            completedBefore,
            batchSize,
            cancellationToken
        );
}
