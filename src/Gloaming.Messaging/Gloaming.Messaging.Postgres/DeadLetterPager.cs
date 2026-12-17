using System.Data.Common;
using System.Security.Cryptography;
using System.Text.Json;

namespace Gloaming.Messaging.Postgres;

// Keyset paging shared by inbox and outbox dead letters. A continuation scope always binds the
// store, the table's schema and name, the lane and the failure-code filter, so a position from
// another table, lane or filter rejects before database work. Stores keep their own lane filters,
// columns and lifecycle commands.
internal sealed class DeadLetterPager(string store, StorageTable table)
{
    // Validates a store's public query before any storage work; argument errors name that query.
    internal Request Admit(
        IReadOnlyList<string> lane,
        (int PageSize, string? FailureCode, string? After) query
    )
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(query.PageSize, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(query.PageSize, 100);
        if (query.FailureCode is { } code && !MessagingFailureRules.IsCode(code))
            throw new ArgumentException(
                $"Use a nonblank failure code of at most {MessagingFailureRules.MaximumCodeLength} characters.",
                nameof(query)
            );

        string?[] identity = [store, table.Schema, table.Name, .. lane, query.FailureCode];
        string scope = Convert.ToHexString(
            SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(identity))
        );
        var cursor = query.After is null ? null : DeadLetterCursor.Decode(query.After, scope);
        return new(scope, query.PageSize, query.FailureCode, cursor);
    }

    // The filter, order and limit after a store's lane predicate. One row more than the page is
    // read, so a continuation is returned only when another row exists.
    internal static string Page(DbCommand command, Request request)
    {
        string sql = "";
        if (request.FailureCode is { } code)
        {
            sql += " AND last_failure_code = @code";
            PostgresSql.Parameter(command, "code", code);
        }

        if (request.After is { } cursor)
        {
            sql += " AND (dead_lettered_at, message_id) > (@afterAt, @afterId)";
            PostgresSql.Parameter(command, "afterAt", cursor.DeadLetteredAt);
            PostgresSql.Parameter(command, "afterId", cursor.MessageId);
        }

        PostgresSql.Parameter(command, "limit", request.PageSize + 1);
        return sql + " ORDER BY dead_lettered_at, message_id LIMIT @limit";
    }

    internal static async Task<(TItem[] Items, string? NextCursor)> ReadAsync<TItem>(
        DbCommand command,
        Request request,
        Func<DbDataReader, TItem> item,
        Func<TItem, (DateTimeOffset DeadLetteredAt, Guid MessageId)> position,
        CancellationToken cancellationToken
    )
    {
        List<TItem> observed = [];
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
                observed.Add(item(reader));
        }

        var items = observed.Take(request.PageSize).ToArray();
        string? next = null;
        if (observed.Count > request.PageSize)
        {
            var (deadLetteredAt, messageId) = position(items[^1]);
            next = new DeadLetterCursor(1, request.Scope, deadLetteredAt, messageId).Encode();
        }

        return (items, next);
    }

    internal sealed record Request(
        string Scope,
        int PageSize,
        string? FailureCode,
        DeadLetterCursor? After
    );
}
