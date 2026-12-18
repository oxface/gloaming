using System.Data.Common;
using Gloaming.EntityFrameworkCore;
using Gloaming.EventSourcing.EntityFrameworkCore;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using static Gloaming.EventSourcing.TestSupport.RebuildConsumer;

namespace Gloaming.EventSourcing.TestSupport;

public abstract class GuardTests(TestDatabase provider)
{
    [Fact]
    public async Task DirectAggregateStateMutationIsRejected()
    {
        var (connection, id) = await SeedAsync(provider);
        await using var database = Open(provider, connection);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        (await database.Set<BalanceRow>().SingleAsync(Token)).State =
            System.Text.Json.JsonSerializer.SerializeToElement(new Balance(99));
        Assert.Throws<InvalidOperationException>(() => database.SaveChanges());
        await transaction.RollbackAsync(Token);
        await AssertCommittedAsync(provider, connection, id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RebuildingRequiresItsNativeTransactionAndFreshTracker(bool tracked)
    {
        var (connection, id) = await SeedAsync(provider);
        await using var database = Open(provider, connection);
        await using var transaction = tracked
            ? await database.Database.BeginTransactionAsync(Token)
            : null;
        if (tracked)
            await database.Set<BalanceRow>().SingleAsync(Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new LedgerRebuilder(database).RebuildAsync(id, Token)
        );
        Assert.False(database.ChangeTracker.HasChanges());
        await AssertCommittedAsync(provider, connection, id);
    }

    [Theory]
    [InlineData("sync")]
    [InlineData("async")]
    public async Task AnAppendSaveReadsNothingBeforeItsWrites(string save)
    {
        var (connection, id) = await SeedAsync(provider);
        var reads = new SaveReads();
        var services = new ServiceCollection();
        services.AddEventStreamValidation<LedgerDatabase>();
        services.AddDbContext<LedgerDatabase>(
            (dependencies, options) =>
                options
                    .UseLedger(provider, connection)
                    .AddInterceptors(reads)
                    .ConfigureGloamingCapabilities<LedgerDatabase>(dependencies)
        );
        await using var container = services.BuildServiceProvider();
        await using var scope = container.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<LedgerDatabase>();
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        // The test clock repeats the stream's last time, so the append leaves both timestamps
        // unmodified: the case the guard once confirmed with a stored read.
        var store = new LedgerStore(database);
        var ledger = (await store.GetForWritingAsync(id, cancellationToken: Token))!;
        ledger.Move(5);
        await store.AppendAsync(ledger, Token);
        reads.Observe = true;
        if (save == "sync")
            database.SaveChanges();
        else
            await database.SaveChangesAsync(Token);
        reads.Observe = false;
        await transaction.CommitAsync(Token);

        Assert.Empty(reads.Selects);
        await AssertCommittedAsync(provider, connection, id, 20, 3);
    }

    // The event-stream guards add no scan of their own. With automatic detection on, the save
    // coordinator scans once for them and EF once more after it. With it off nothing scans the
    // tracker: the append and the rebuild detect the stream header they change, so the save
    // still writes it, and a consumer edit counts only once the consumer detects it.
    [Theory]
    [InlineData("append", true)]
    [InlineData("append", false)]
    [InlineData("rebuild", true)]
    [InlineData("rebuild", false)]
    public async Task TheGuardScansOnlyWithAutomaticDetection(string save, bool autoDetect)
    {
        var (connection, id) = await SeedAsync(provider);
        if (save == "rebuild")
            await ExecuteAsync(provider, connection, SetStateSql(provider, "[]"));

        Guid stamp = await StampAsync();
        await using (var database = Open(provider, connection))
        {
            database.ChangeTracker.AutoDetectChangesEnabled = autoDetect;
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            if (save == "append")
            {
                var store = new LedgerStore(database);
                var ledger = (await store.GetForWritingAsync(id, cancellationToken: Token))!;
                ledger.Move(5);
                await store.AppendAsync(ledger, Token);
                await database.SaveChangesAsync(Token);
            }
            else
            {
                await new LedgerRebuilder(database).RebuildAsync(id, Token);
            }

            Assert.Equal(autoDetect ? 2 : 0, database.SaveDetections);
            await transaction.CommitAsync(Token);
        }

        if (save == "append")
            await AssertCommittedAsync(provider, connection, id, 20, 3);
        else
            await AssertCommittedAsync(provider, connection, id);

        // Both writes replace the header's concurrency stamp, which only the header's own
        // detection makes EF write when automatic detection is off.
        Assert.NotEqual(stamp, await StampAsync());

        await using var tampering = Open(provider, connection);
        tampering.ChangeTracker.AutoDetectChangesEnabled = autoDetect;
        await using var tamper = await tampering.Database.BeginTransactionAsync(Token);
        (await tampering.Set<BalanceRow>().SingleAsync(Token)).State =
            System.Text.Json.JsonSerializer.SerializeToElement(new Balance(99));
        if (!autoDetect)
        {
            Assert.Equal(0, tampering.SaveChanges());
            Assert.Equal(0, tampering.SaveDetections);
            tampering.ChangeTracker.DetectChanges();
        }

        var error = Assert.Throws<InvalidOperationException>(() => tampering.SaveChanges());
        Assert.Equal(
            "Aggregate state cannot change independently of its registered append.",
            error.Message
        );
        Assert.Equal(autoDetect ? 1 : 0, tampering.SaveDetections);
        await tamper.RollbackAsync(Token);

        async Task<Guid> StampAsync()
        {
            await using var observer = Open(provider, connection);
            var header = await observer.Set<LedgerStream>().AsNoTracking().SingleAsync(Token);
            return header.ConcurrencyStamp;
        }
    }

    private sealed class SaveReads : DbCommandInterceptor
    {
        internal bool Observe { get; set; }
        internal List<string> Selects { get; } = [];

        public override InterceptionResult<DbDataReader> ReaderExecuting(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result
        )
        {
            Record(command);
            return result;
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            Record(command);
            return ValueTask.FromResult(result);
        }

        private void Record(DbCommand command)
        {
            if (
                Observe
                && command.CommandText.TrimStart().StartsWith("SELECT", StringComparison.Ordinal)
            )
                Selects.Add(command.CommandText);
        }
    }

    [Fact]
    public async Task MissingStateBindingCannotFallBackToRawAggregateLoading()
    {
        var (connection, _) = await SeedAsync(provider);
        await using var database = Open(provider, connection);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new UnconfiguredStore(database).GetForWritingAsync(
                Guid.NewGuid(),
                cancellationToken: Token
            )
        );
        Assert.Equal(
            "Configure the registered inline aggregate state before writing.",
            error.Message
        );
        Assert.Empty(database.ChangeTracker.Entries());
    }

    private sealed class UnconfiguredStore(LedgerDatabase database)
        : EventStore<Ledger, Movement, LedgerStream, StoredEventRecord>(
            database,
            new Mapping(),
            TimeProvider.System
        )
    {
        protected override LedgerStream CreateStream(Guid id) => new();
    }

    private sealed class Mapping : EventRecordMapping<Movement, LedgerStream, StoredEventRecord>
    {
        public override string StreamType => "ledger";

        public override StoredEventRecord ToRow(Movement @event, LedgerStream capturedHeader) =>
            throw new NotSupportedException();
    }
}
