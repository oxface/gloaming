using System.Data.Common;
using Gloaming.Messaging.StorageAuthoring;

namespace Gloaming.Messaging.Postgres;

// PostgreSQL keyset paging for inbox and outbox dead letters, after the lane predicate a store adds.
// DeadLetterPageRequest admits the query and encodes continuations; this adds the SQL.
internal static class PostgresDeadLetterPager
{
    // The filter, order and limit after a store's lane predicate.
    internal static string Page(DbCommand command, DeadLetterPageRequest request)
    {
        string sql = "";
        if (request.FailureCode is { } code)
        {
            sql += " AND last_failure_code = @code";
            PostgresSql.Parameter(command, "code", code);
        }

        if (request.After is { } after)
        {
            sql += " AND (dead_lettered_at, message_id) > (@afterAt, @afterId)";
            PostgresSql.Parameter(command, "afterAt", after.DeadLetteredAt);
            PostgresSql.Parameter(command, "afterId", after.MessageId);
        }

        PostgresSql.Parameter(command, "limit", request.MaxReadRows);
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
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
                observed.Add(item(reader));
        }

        return request.Page(observed);
    }
}
