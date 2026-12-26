using Gloaming.EventSourcing.EventStoreBehaviour;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using static Gloaming.EventSourcing.EventStoreBehaviour.RebuildConsumer;

namespace Gloaming.EventSourcing.Sqlite.Tests;

// The consumer began the transaction on its own connection and gave it to the context with
// Database.UseTransactionAsync. The store asks only whether the context's transaction is open, so
// SQLite is enough.
public sealed class AdoptedTransactionTests(SqliteFixture sqlite)
{
    private readonly SqliteDatabase _provider = new(sqlite);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Append_InATransactionBegunOutsideTheContext_IsStoredOnlyWithTheConsumersCommit(
        bool commits
    )
    {
        var (connection, id) = await SeedAsync(_provider);
        await using var session = _provider.Connect(connection);
        await session.OpenAsync(Token);
        await using var transaction = await session.BeginTransactionAsync(Token);
        await using (var database = Open(_provider, connection))
        {
            database.Database.SetDbConnection(session);
            await database.Database.UseTransactionAsync(transaction, Token);
            var store = new LedgerStore(database);
            var ledger = (await store.GetForWritingAsync(id, cancellationToken: Token))!;
            ledger.Move(1);
            await store.AppendAsync(ledger, Token);
            await database.SaveChangesAsync(Token);
        }

        await AssertCommittedAsync(_provider, connection, id);

        if (commits)
        {
            await transaction.CommitAsync(Token);
            await AssertCommittedAsync(_provider, connection, id, 16, 3);
        }
        else
        {
            await transaction.RollbackAsync(Token);
            await AssertCommittedAsync(_provider, connection, id);
        }
    }
}
