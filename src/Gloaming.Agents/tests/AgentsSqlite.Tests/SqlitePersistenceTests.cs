using System.Data.Common;
using Gloaming.Agents.Behaviour;
using Gloaming.Samples.AgentPersistenceDemo;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Agents.Sqlite.Tests;

public sealed partial class SqlitePersistenceTests(SqliteFixture sqlite)
    : PersistenceBehaviour(new SqliteDatabase(sqlite))
{
    // EF's SQLite provider begins IMMEDIATE transactions, which already hold the database's
    // single write lock until they end.
    protected override Task LockDocumentAsync(
        DemoContext database,
        CancellationToken cancellationToken
    ) => Task.CompletedTask;

    // BEGIN itself fails with the database's busy error once a one-second wait elapses.
    protected override async Task AssertSecondWriterRefusedAsync(string connection)
    {
        await using var blocked = Open(Provider.WithWriterWait(connection, 1));
        var refused = await Assert.ThrowsAnyAsync<DbException>(() =>
            blocked.Database.BeginTransactionAsync(Token)
        );
        Assert.True(Provider.IsWriterExcluded(refused), refused.ToString());
    }
}
