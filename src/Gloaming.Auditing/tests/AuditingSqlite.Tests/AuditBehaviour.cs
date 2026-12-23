using Gloaming.Auditing.EntityFrameworkCore;
using Gloaming.Auditing.TestSupport;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;

// No server: each test creates its own database file.
[assembly: AssemblyFixture(typeof(SqliteFixture))]

namespace Gloaming.Auditing.Sqlite.Tests;

public sealed class SqliteGuardTests(SqliteFixture sqlite) : GuardTests(new SqliteDatabase(sqlite));

public sealed class SqliteTransactionTests(SqliteFixture sqlite)
    : TransactionTests(new SqliteDatabase(sqlite))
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
