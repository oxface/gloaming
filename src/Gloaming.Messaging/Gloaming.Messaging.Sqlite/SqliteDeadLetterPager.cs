using System.Data.Common;
using Gloaming.Messaging.StorageAuthoring;

namespace Gloaming.Messaging.Sqlite;

// The SQL half of dead-letter keyset paging, shared by the inbox and outbox readers. The rules
// half (admission, scope, continuation) is DeadLetterPageRequest.
internal static class SqliteDeadLetterPager
{
    // The filter, order and limit after a store's lane predicate. Message ids are lowercase text,
    // whose order is the order of the GUID's bytes as PostgreSQL compares them.
    internal static string Page(DbCommand command, DeadLetterPageRequest request)
    {
        string sql = "";
        if (request.FailureCode is { } code)
        {
            sql += " AND last_failure_code = @code";
            SqliteSql.Parameter(command, "code", code);
        }

        if (request.After is { } after)
        {
            sql += " AND (dead_lettered_at, message_id) > (@afterAt, @afterId)";
            SqliteSql.Parameter(command, "afterAt", after.DeadLetteredAt);
            SqliteSql.Parameter(command, "afterId", after.MessageId);
        }

        SqliteSql.Parameter(command, "limit", request.MaxReadRows);
        return sql + " ORDER BY dead_lettered_at, message_id LIMIT @limit";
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
            var reader = await DatabaseCancellation.RunAsync(
                command.ExecuteReaderAsync,
                cancellationToken
            )
        )
        {
            while (await DatabaseCancellation.RunAsync(reader.ReadAsync, cancellationToken))
                observed.Add(item(reader));
        }

        return request.Page(observed);
    }
}
