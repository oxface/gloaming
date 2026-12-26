using System.Data.Common;
using Gloaming.EventSourcing.EventStoreBehaviour;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using static Gloaming.EventSourcing.EventStoreBehaviour.RebuildConsumer;

namespace Gloaming.EventSourcing.Sqlite.Tests;

// The caller's transaction was committed underneath EF, which keeps it as the context's current
// one. The refusals run no command, so one database file is enough.
public sealed class EndedTransactionTests(SqliteFixture sqlite)
{
    private readonly SqliteDatabase _provider = new(sqlite);

    [Fact]
    public async Task Load_AfterTheTransactionEndedUnderneathEf_IsRejectedBeforeAnyQuery()
    {
        var (connection, id) = await SeedAsync(_provider);
        var commands = new CommandTrace();
        await using var database = Open(_provider, connection, commands);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        await transaction.GetDbTransaction().CommitAsync(Token);

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new LedgerStore(database).GetForWritingAsync(id, cancellationToken: Token)
        );

        Assert.Contains("event stream", refused.Message);
        Assert.Empty(commands.Commands);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Load_WhoseTransactionEndsUnderneathEfDuringTheRead_IsRejected(bool existing)
    {
        var (connection, seeded) = await SeedAsync(_provider);
        await using var database = Open(_provider, connection, new CommitAfterRead());
        await using var transaction = await database.Database.BeginTransactionAsync(Token);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new LedgerStore(database).GetForWritingAsync(
                existing ? seeded : Guid.NewGuid(),
                cancellationToken: Token
            )
        );
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Append_AfterTheTransactionEndedUnderneathEf_IsRejectedWithoutTracking(
        bool existing
    )
    {
        var (connection, seeded) = await SeedAsync(_provider);
        Guid id = existing ? seeded : Guid.NewGuid();
        await using var database = Open(_provider, connection);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        var store = new LedgerStore(database);
        var ledger = await store.GetForWritingAsync(id, cancellationToken: Token)
            ?? Ledger.Create(id);
        ledger.Move(1);
        await transaction.GetDbTransaction().CommitAsync(Token);

        await Assert.ThrowsAsync<InvalidOperationException>(() => store.AppendAsync(ledger, Token));

        Assert.Empty(database.ChangeTracker.Entries());
    }

    [Fact]
    public async Task Rebuild_AfterTheTransactionEndedUnderneathEf_IsRejectedBeforeAnyQuery()
    {
        var (connection, id) = await SeedAsync(_provider);
        var commands = new CommandTrace();
        await using var database = Open(_provider, connection, commands);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        await transaction.GetDbTransaction().CommitAsync(Token);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new LedgerRebuilder(database).RebuildAsync(id, Token)
        );

        Assert.Empty(commands.Commands);
    }

    private sealed class CommitAfterRead : DbCommandInterceptor
    {
        public override InterceptionResult DataReaderDisposing(
            DbCommand command,
            DataReaderDisposingEventData eventData,
            InterceptionResult result
        )
        {
            eventData.DataReader.Close();
            command.Transaction!.Commit();
            return result;
        }
    }
}
