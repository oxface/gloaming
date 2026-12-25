using System.Data.Common;
using Gloaming.EventSourcing.EntityFrameworkCore;
using Gloaming.EventSourcing.EventStoreBehaviour;
using Gloaming.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using static Gloaming.EventSourcing.EventStoreBehaviour.RebuildConsumer;

namespace Gloaming.EventSourcing.Sqlite.Tests;

// SQLite's counterpart of the competing-writer classes. EF begins IMMEDIATE transactions, so an
// open one holds the database's write lock from BEGIN and there is never a losing writer.
public sealed class SqliteSingleWriterTests(SqliteFixture sqlite)
    : RegenerationProof(new SqliteDatabase(sqlite))
{
    [Fact]
    public async Task SecondWriter_WhileATransactionIsOpen_FailsToBegin()
    {
        var (connection, _) = await SeedAsync(Provider);
        await using var holder = Open(Provider, connection);
        await using var holding = await holder.Database.BeginTransactionAsync(Token);

        await AssertCompetitorCannotBeginAsync(connection);
    }

    // On a server database a repair overtakes this writer, whose save then fails. Here the repair
    // must wait, so the writer commits what it decided from the damaged state.
    [Fact]
    public async Task DecisionFromCorruptState_WhileACompetingWriterCannotBegin_IsCommitted()
    {
        var (connection, id) = await SeedAsync(Provider);
        await ExecuteAsync(Provider, connection, SetStateSql(Provider, """{"Amount":99}"""));
        await using var writer = Open(Provider, connection);
        await using var transaction = await writer.Database.BeginTransactionAsync(Token);
        var store = new LedgerStore(writer);
        var ledger = (await store.GetForWritingAsync(id, cancellationToken: Token))!;
        ledger.Move(-90); // Eligible only under the damaged state.
        await store.AppendAsync(ledger, Token);

        await AssertCompetitorCannotBeginAsync(connection);
        await writer.SaveChangesAsync(Token);
        await transaction.CommitAsync(Token);

        await AssertCommittedAsync(Provider, connection, id, 9, 3);
    }

    [Fact]
    public async Task Regeneration_WhileACompetingWriterCannotBegin_CompletesOnTheFirstAttempt()
    {
        var (connection, id) = await SeedAsync(Provider);
        var native = new SaveObservation(Isolation)
        {
            BeforeSave = () => AssertCompetitorCannotBeginAsync(connection),
        };
        await using var container = Services(connection, native).BuildServiceProvider();

        var result = await Executor(container)
            .RegenerateAsync(id, new() { MaxAttempts = 3 }, cancellationToken: Token);

        Assert.Equal(AggregateRegenerationStatus.Completed, result.Status);
        Assert.Equal(1, result.Attempts);
        AssertDisposed([Assert.Single(native.Contexts)]);
        await AssertCommittedAsync(Provider, connection, id);
    }

    // The competitor's BEGIN waits one second for the lock and is then refused.
    private async Task AssertCompetitorCannotBeginAsync(string connection)
    {
        await using var competitor = Open(Provider, Provider.WithWriterWait(connection, 1));
        var refused = await Assert.ThrowsAnyAsync<DbException>(() =>
            competitor.Database.BeginTransactionAsync(Token)
        );
        Assert.True(Provider.IsWriterExcluded(refused), refused.ToString());
    }
}
