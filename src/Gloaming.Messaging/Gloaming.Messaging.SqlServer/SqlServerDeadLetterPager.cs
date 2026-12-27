using System.Data.Common;
using Gloaming.Messaging.StorageAuthoring;

namespace Gloaming.Messaging.SqlServer;

// SQL Server keyset paging for inbox and outbox dead letters, after the lane predicate a store adds.
// DeadLetterPageRequest admits the query and encodes continuations; this adds the SQL.
internal static class SqlServerDeadLetterPager
{
    // The lane query of a store as SELECT TOP (@limit) {columns} FROM {table} WHERE {lane}, plus the
    // filter, position and order. SQL Server has no row-value comparison, so the position is
    // spelled out; uniqueidentifier ordering is SQL Server's own on both sides.
    internal static string Page(
        DbCommand command,
        DeadLetterPageRequest request,
        string columns,
        string table,
        string lane
    )
    {
        string sql = $"SELECT TOP (@limit) {columns} FROM {table} WHERE {lane}";
        if (request.FailureCode is { } code)
        {
            sql += " AND last_failure_code = @code";
            SqlServerSql.Parameter(command, "code", code);
        }

        if (request.After is { } after)
        {
            sql +=
                " AND (dead_lettered_at > @afterAt OR (dead_lettered_at = @afterAt AND message_id > @afterId))";
            SqlServerSql.Parameter(command, "afterAt", after.DeadLetteredAt);
            SqlServerSql.Parameter(command, "afterId", after.MessageId);
        }

        SqlServerSql.Parameter(command, "limit", request.MaxReadRows);
        return sql + " ORDER BY dead_lettered_at, message_id";
    }

    internal static async Task<DeadLetterPage<TItem>> ReadAsync<TItem>(
        DbCommand command,
        DeadLetterPageRequest request,
        Func<DbDataReader, TItem> item,
        CancellationToken cancellationToken
    )
        where TItem : IDeadLetter
    {
        List<TItem> observed = [];
        await using (
            var reader = await DriverCallCancellation.RunAsync(
                command.ExecuteReaderAsync,
                cancellationToken
            )
        )
        {
            while (await DriverCallCancellation.RunAsync(reader.ReadAsync, cancellationToken))
                observed.Add(item(reader));
        }

        return request.Page(observed);
    }
}
