using System.Text.Json;
using Gloaming.EventSourcing.EntityFrameworkCore;
using Gloaming.EventSourcing.EventStoreBehaviour;
using Gloaming.Tests.Infrastructure;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using static Gloaming.EventSourcing.EventStoreBehaviour.RebuildConsumer;

namespace Gloaming.EventSourcing.SqlServer.IntegrationTests;

// The shared mixed-save proof, plus the documented limit of a unique violation in such a save on
// SQL Server and the remedy that the package README gives: two saves in one transaction.
public sealed class SqlServerMixedSaveTests(SqlServerFixture sqlServer)
    : MixedSaveBehaviour(new SqlServerDatabase(sqlServer))
{
    private readonly SqlServerDatabase _provider = new(sqlServer);

    // The limit, not the wish: in a batch EF names the event envelope although the label failed,
    // and only the error's text names the violated table.
    [Fact]
    public async Task UniqueViolation_OfANonStreamRowInAStreamSave_IsTakenForAStreamConflictOnSqlServer()
    {
        var (connection, id) = await SeedAsync(_provider);
        await SeedLabelAsync(connection, "taken");

        await using var database = Open(_provider, connection);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        var store = new LedgerStore(database);
        var ledger = (await store.GetForWritingAsync(id, cancellationToken: Token))!;
        ledger.Move(1);
        await store.AppendAsync(ledger, Token);
        database.Add(new LedgerLabel { Name = "taken" });
        var failure = await Assert.ThrowsAsync<DbUpdateException>(() =>
            database.SaveChangesAsync(Token)
        );

        AssertViolates(failure, 2627);
        Assert.All(failure.Entries, entry => Assert.IsType<StoredEventRecord>(entry.Entity));
        Assert.True(IsStreamConflict(failure), Chain(failure));
    }

    // A row that references a stream created in the same transaction can only be saved after it.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UniqueViolation_OfANonStreamRowInASaveOfItsOwn_IsNotAStreamConflict(
        bool appendFirst
    )
    {
        var (connection, id) = await SeedAsync(_provider);

        var failure = await FailInTwoSavesAsync(
            connection,
            id,
            () => SeedLabelAsync(connection, "new"),
            appendFirst
        );

        AssertViolates(failure, 2627);
        Assert.False(IsStreamConflict(failure), Chain(failure));
    }

    [Fact]
    public async Task LostCreation_WithNonStreamRowsSavedBeforeTheAppend_IsAStreamConflict()
    {
        var (connection, _) = await SeedAsync(_provider);
        Guid id = Guid.NewGuid();

        var failure = await FailInTwoSavesAsync(connection, id, async () =>
        {
            await using var other = Open(_provider, connection);
            await using var transaction = await other.Database.BeginTransactionAsync(Token);
            var store = new LedgerStore(other);
            Assert.Null(await store.GetForWritingAsync(id, cancellationToken: Token));
            await store.AppendAsync(Ledger.Create(id), Token);
            await other.SaveChangesAsync(Token);
            await transaction.CommitAsync(Token);
        });

        AssertViolates(failure, 2627);
        Assert.True(IsStreamConflict(failure), Chain(failure));
    }

    // The other writer leaves the header alone; a changed one would fail the append first, as a
    // concurrency failure.
    [Fact]
    public async Task TakenPosition_WithNonStreamRowsSavedBeforeTheAppend_IsAStreamConflict()
    {
        var (connection, id) = await SeedAsync(_provider);

        var failure = await FailInTwoSavesAsync(connection, id, async () =>
        {
            await using var other = Open(_provider, connection);
            other.Add(
                new StoredEventRecord
                {
                    EventId = Guid.CreateVersion7(),
                    StreamId = id,
                    StreamVersion = 3,
                    EventName = "movement",
                    SchemaVersion = 1,
                    Payload = JsonSerializer.SerializeToElement(new Movement(1)),
                }
            );
            await other.SaveChangesAsync(Token);
        });

        AssertViolates(failure, 2601);
        Assert.True(IsStreamConflict(failure), Chain(failure));
    }

    // The README's remedy: the application's rows in one save and the append in another, both in
    // one transaction. The other writer commits after the stream was read.
    private async Task<DbUpdateException> FailInTwoSavesAsync(
        string connection,
        Guid id,
        Func<Task> otherWriter,
        bool appendFirst = false
    )
    {
        await using var database = Open(_provider, connection);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        var store = new LedgerStore(database);
        var ledger = await store.GetForWritingAsync(id, cancellationToken: Token);
        if (ledger is null)
            ledger = Ledger.Create(id);
        else
            ledger.Move(1);
        await otherWriter();

        return await Assert.ThrowsAsync<DbUpdateException>(async () =>
        {
            if (appendFirst)
                await AppendAsync();
            database.Add(new LedgerLabel { Name = "new" });
            await database.SaveChangesAsync(Token);
            if (!appendFirst)
                await AppendAsync();
        });

        async Task AppendAsync()
        {
            await store.AppendAsync(ledger, Token);
            await database.SaveChangesAsync(Token);
        }
    }

    private async Task SeedLabelAsync(string connection, string name)
    {
        await using var database = Open(_provider, connection);
        database.Add(new LedgerLabel { Name = name });
        await database.SaveChangesAsync(Token);
    }

    private bool IsStreamConflict(DbUpdateException failure) =>
        EventStreamConflicts.IsStreamConflict(failure, new DatabaseUniqueViolations(_provider));

    private static void AssertViolates(DbUpdateException failure, int number)
    {
        var error = Assert.IsType<SqlException>(failure.InnerException);
        Assert.Equal(number, error.Number);
    }
}
