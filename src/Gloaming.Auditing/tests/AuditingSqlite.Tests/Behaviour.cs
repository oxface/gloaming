using Gloaming.Auditing.Behaviour;
using Gloaming.Auditing.EntityFrameworkCore;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Auditing.Sqlite.Tests;

public sealed class SqliteGuardTests(SqliteFixture sqlite)
    : GuardBehaviour(new SqliteDatabase(sqlite));

public sealed class SqliteRemovalSqlTests(SqliteFixture sqlite)
    : RemovalSqlBehaviour(
        new SqliteDatabase(sqlite),
        """
        DELETE FROM audit_entries
        WHERE id IN (
            SELECT id FROM audit_entries
            WHERE occurred_at < @before ORDER BY occurred_at LIMIT 1000);
        """
    );

public sealed class SqliteTransactionTests(SqliteFixture sqlite)
    : TransactionBehaviour(new SqliteDatabase(sqlite))
{
    // EF's SQLite provider stores the occurrence time as text: it translates equality but
    // neither a range comparison nor an ordering, so the reader orders in memory.
    protected override async Task<Guid[]> ReadTimelineAsync(IQueryable<AuditRecord> item)
    {
        var occurredAt = (await item.FirstAsync(Token)).OccurredAt;
        Assert.NotEmpty(await item.Where(row => row.OccurredAt == occurredAt).ToArrayAsync(Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            item.Where(row => row.OccurredAt > occurredAt).ToArrayAsync(Token)
        );
        await Assert.ThrowsAsync<NotSupportedException>(() =>
            item.OrderBy(row => row.OccurredAt).ToArrayAsync(Token)
        );
        return
        [
            .. (await item.ToArrayAsync(Token))
                .OrderBy(row => row.OccurredAt)
                .ThenBy(row => row.Id)
                .Select(row => row.Id),
        ];
    }
}
