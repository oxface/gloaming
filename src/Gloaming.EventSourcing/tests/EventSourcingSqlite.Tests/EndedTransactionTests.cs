using System.Data.Common;
using Gloaming.EventSourcing.EntityFrameworkCore;
using Gloaming.EventSourcing.EventStoreBehaviour;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using static Gloaming.EventSourcing.EventStoreBehaviour.RebuildConsumer;

namespace Gloaming.EventSourcing.Sqlite.Tests;

// The caller's transaction was committed underneath EF, which keeps it as the context's current
// one. The Gloaming.EntityFrameworkCore suites prove on every database that CallerTransaction no
// longer finds it; what an operation then does needs no database of its own kind, so SQLite is enough.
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

    // A read may run without a transaction, but not outside the one that the caller believes it is in.
    [Theory]
    [InlineData("history")]
    [InlineData("history before")]
    [InlineData("history after")]
    [InlineData("empty part")]
    [InlineData("state")]
    public async Task Read_AfterTheTransactionEndedUnderneathEf_IsRejectedBeforeAnyQuery(
        string read
    )
    {
        var (connection, _) = await SeedAsync(_provider);
        var commands = new CommandTrace();
        await using var database = Open(_provider, connection, commands);
        var stream = await database.Set<LedgerStream>().AsNoTracking().SingleAsync(Token);
        var history = new LedgerHistoryReader(database);
        Func<Task> reading = read switch
        {
            "history" => () => history.ReadAsync(stream, cancellationToken: Token),
            "history before" => () => history.ReadBeforeAsync(stream, cancellationToken: Token),
            "history after" => () => history.ReadAfterAsync(stream, 0, cancellationToken: Token),
            "empty part" => () =>
                history.ReadAfterAsync(stream, stream.Version, cancellationToken: Token),
            _ => () =>
                new InlineStateReader<LedgerStream, BalanceRow>(database).ReadAsync(stream, Token),
        };
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        await reading();
        await transaction.GetDbTransaction().CommitAsync(Token);
        commands.Commands.Clear();

        await Assert.ThrowsAsync<InvalidOperationException>(reading);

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
