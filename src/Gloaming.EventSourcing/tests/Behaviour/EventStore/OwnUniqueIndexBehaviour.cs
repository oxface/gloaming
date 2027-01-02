using System.Text.Json;
using Gloaming.EventSourcing.EntityFrameworkCore;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using static Gloaming.EventSourcing.EventStoreBehaviour.RebuildConsumer;

namespace Gloaming.EventSourcing.EventStoreBehaviour;

// A unique index of the application's own on a stream table, told apart from a lost race. The
// stores' clock stands still, so an index on a recorded time lets one stream at a time reach
// version 2: the rule "one active stream". Each database's suite adds what its driver reports for
// a new stream.
public abstract class OwnUniqueIndexBehaviour(TestDatabase provider)
{
    public enum Mapping
    {
        StateIndex = 1,
        HeaderIndex = 2,
        Renamed = 3,
        GeneratedColumn = 4,
        WiderKeys = 5,
        LongNames = 6,
        SharedName = 7,
    }

    public enum Race
    {
        Creation = 1,
        Position = 2,
        MissingState = 3,
    }

    protected TestDatabase Provider => provider;

    // The mappings that only change names matter where the driver reports one.
    public static TheoryData<Mapping, Race> Races() =>
        new MatrixTheoryData<Mapping, Race>(
            [Mapping.StateIndex, Mapping.HeaderIndex, Mapping.Renamed, Mapping.GeneratedColumn],
            Enum.GetValues<Race>()
        );

    [Theory]
    [InlineData(Mapping.StateIndex)]
    [InlineData(Mapping.HeaderIndex)]
    [InlineData(Mapping.Renamed)]
    public async Task OwnIndex_ViolatedByAnAppend_IsNotAStreamConflict(Mapping mapping)
    {
        string connection = await CreateAsync(mapping);

        var failure = await ViolateByAppendAsync(mapping, connection);

        Assert.False(IsStreamConflict(failure), Chain(failure));
    }

    [Theory]
    [MemberData(nameof(Races))]
    public async Task LostRace_BesideAnIndexOfTheApplication_IsAStreamConflict(
        Mapping mapping,
        Race race
    )
    {
        string connection = await CreateAsync(mapping);

        var failure = await LoseAsync(mapping, connection, race);

        Assert.True(IsStreamConflict(failure), Chain(failure));
    }

    // One batch updates the rows of every stream before it inserts their events. A
    // detached row no longer says what the save did with it.
    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(2, true)]
    public async Task TakenPosition_InASaveOfSeveralStreams_IsAStreamConflict(
        int victim,
        bool detachesRows
    )
    {
        string connection = await CreateAsync(Mapping.GeneratedColumn);
        Guid[] ids = [Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()];
        foreach (Guid id in ids)
            await WriteAsync(Mapping.GeneratedColumn, connection, id);

        await using var database = Open(Mapping.GeneratedColumn, connection);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        var store = new LedgerStore(database);
        foreach (Guid id in ids)
            await StageAsync(store, id);
        await TakePositionAsync(Mapping.GeneratedColumn, connection, ids[victim]);
        var failure = await Assert.ThrowsAsync<DbUpdateException>(() =>
            database.SaveChangesAsync(Token)
        );
        if (detachesRows)
            foreach (var entry in failure.Entries)
                entry.State = EntityState.Detached;

        Assert.True(IsStreamConflict(failure), Chain(failure));
    }

    protected bool IsStreamConflict(DbUpdateException failure) =>
        EventStreamConflicts.IsStreamConflict(failure, new DatabaseUniqueViolations(provider));

    protected async Task<string> CreateAsync(Mapping mapping)
    {
        string connection = await provider.CreateDatabaseAsync(Token);
        await using var database = Open(mapping, connection);
        await database.Database.EnsureCreatedAsync(Token);
        return connection;
    }

    // One stream is active, and the second becomes active by its second event.
    protected async Task<DbUpdateException> ViolateByAppendAsync(Mapping mapping, string connection)
    {
        Guid second = Guid.NewGuid();
        await WriteAsync(mapping, connection, Guid.NewGuid(), 2);
        await WriteAsync(mapping, connection, second);
        return await Assert.ThrowsAsync<DbUpdateException>(() =>
            WriteAsync(mapping, connection, second)
        );
    }

    // One stream is active, and the second is created with two events.
    protected async Task<DbUpdateException> ViolateByCreationAsync(
        Mapping mapping,
        string connection
    )
    {
        await WriteAsync(mapping, connection, Guid.NewGuid(), 2);
        return await Assert.ThrowsAsync<DbUpdateException>(() =>
            WriteAsync(mapping, connection, Guid.NewGuid(), 2)
        );
    }

    protected async Task<DbUpdateException> LoseAsync(Mapping mapping, string connection, Race race)
    {
        Guid id = Guid.NewGuid();
        if (race == Race.Creation)
            return await Assert.ThrowsAsync<DbUpdateException>(() =>
                WriteAsync(mapping, connection, id, 1, () => WriteAsync(mapping, connection, id))
            );

        await WriteAsync(mapping, connection, id);
        if (race == Race.Position)
            return await Assert.ThrowsAsync<DbUpdateException>(() =>
                WriteAsync(mapping, connection, id, 1, () =>
                    TakePositionAsync(mapping, connection, id)
                )
            );

        await using (var setup = Open(mapping, connection))
            await setup.Set<BalanceRow>().ExecuteDeleteAsync(Token);
        return await Assert.ThrowsAsync<DbUpdateException>(() =>
            RebuildAsync(mapping, connection, id, () => RebuildAsync(mapping, connection, id))
        );
    }

    private LedgerDatabase Open(Mapping mapping, string connection, Func<Task>? beforeSave = null)
    {
        var options = new DbContextOptionsBuilder<LedgerDatabase>().UseLedger(provider, connection);
        if (beforeSave is not null)
            options.AddInterceptors(new OtherWriter(beforeSave));
        return mapping switch
        {
            Mapping.StateIndex => new StateIndexDatabase(options.Options),
            Mapping.HeaderIndex => new HeaderIndexDatabase(options.Options),
            Mapping.Renamed => new RenamedDatabase(options.Options),
            Mapping.GeneratedColumn => new GeneratedColumnDatabase(options.Options),
            Mapping.WiderKeys => new WiderKeysDatabase(options.Options),
            Mapping.LongNames => new LongNamesDatabase(options.Options),
            Mapping.SharedName => new SharedNameDatabase(options.Options),
            _ => throw new ArgumentOutOfRangeException(nameof(mapping)),
        };
    }

    // A whole transaction that creates the stream or appends to it. The other writer commits after
    // the stream was read and before the save.
    private async Task WriteAsync(
        Mapping mapping,
        string connection,
        Guid id,
        int events = 1,
        Func<Task>? otherWriter = null
    )
    {
        await using var database = Open(mapping, connection, otherWriter);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        await StageAsync(new LedgerStore(database), id, events);
        await database.SaveChangesAsync(Token);
        await transaction.CommitAsync(Token);
    }

    private static async Task StageAsync(LedgerStore store, Guid id, int events = 1)
    {
        var ledger = await store.GetForWritingAsync(id, cancellationToken: Token);
        if (ledger is null)
        {
            ledger = Ledger.Create(id);
            events--;
        }

        for (int count = 0; count < events; count++)
            ledger.Move(1);
        await store.AppendAsync(ledger, Token);
    }

    private async Task RebuildAsync(
        Mapping mapping,
        string connection,
        Guid id,
        Func<Task>? otherWriter = null
    )
    {
        await using var database = Open(mapping, connection, otherWriter);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        await new LedgerRebuilder(database).RebuildAsync(id, Token);
        await transaction.CommitAsync(Token);
    }

    // An event at version 2 that leaves the header alone; a changed header would fail the append
    // first, as a concurrency failure.
    private async Task TakePositionAsync(Mapping mapping, string connection, Guid id)
    {
        await using var database = Open(mapping, connection);
        database.Add(
            new StoredEventRecord
            {
                EventId = Guid.CreateVersion7(),
                StreamId = id,
                StreamVersion = 2,
                EventName = "movement",
                SchemaVersion = 1,
                Payload = JsonSerializer.SerializeToElement(new Movement(1)),
            }
        );
        await database.SaveChangesAsync(Token);
    }

    private class StateIndexDatabase(DbContextOptions<LedgerDatabase> options)
        : LedgerDatabase(options)
    {
        private readonly TestDatabase _provider = LedgerOptions.Provider(options);

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder
                .Entity<BalanceRow>()
                .HasIndex(row => row.RecordedAt)
                .IsUnique()
                .HasFilter($"{_provider.Quote("Version")} >= 2")
                .HasDatabaseName("one_active");
        }
    }

    private sealed class HeaderIndexDatabase(DbContextOptions<LedgerDatabase> options)
        : LedgerDatabase(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder
                .Entity<LedgerStream>()
                .HasIndex(row => row.CreatedAt)
                .IsUnique()
                .HasFilter("version >= 2")
                .HasDatabaseName("one_active");
        }
    }

    // EF writes the tables in the order of their names: the state comes before the header, so a lost
    // insert of it meets the key, not the header's stamp.
    private sealed class RenamedDatabase(DbContextOptions<LedgerDatabase> options)
        : StateIndexDatabase(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            var stream = modelBuilder.Entity<LedgerStream>();
            stream.ToTable("accounts", "books").HasKey(row => row.Id).HasName("account_key");
            var stored = modelBuilder.Entity<StoredEventRecord>();
            stored.ToTable("entries", "journal").HasKey(row => row.EventId).HasName("entry_key");
            stored
                .HasIndex(row => new { row.StreamId, row.StreamVersion })
                .HasDatabaseName("entry_position");
            var balance = modelBuilder.Entity<BalanceRow>();
            balance
                .ToTable("account_state", "reports")
                .HasKey(row => row.LedgerId)
                .HasName("state_key");
        }
    }

    // The update of the state row returns a value, so EF reads the batch's results one by one and
    // names one row for a failure instead of all.
    private sealed class GeneratedColumnDatabase(DbContextOptions<LedgerDatabase> options)
        : LedgerDatabase(options)
    {
        private readonly TestDatabase _provider = LedgerOptions.Provider(options);

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder
                .Entity<BalanceRow>()
                .Property<long>("NextVersion")
                .HasComputedColumnSql($"{_provider.Quote("Version")} + 1", true);
        }
    }

    // Unique constraints of the application that a lost race violates too, because they add a
    // column to the stream's own.
    private sealed class WiderKeysDatabase(DbContextOptions<LedgerDatabase> options)
        : LedgerDatabase(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder
                .Entity<LedgerStream>()
                .HasAlternateKey(row => new { row.StreamType, row.Id })
                .HasName("wider_header");
            modelBuilder
                .Entity<BalanceRow>()
                .HasIndex(row => new { row.LedgerId, row.Version })
                .IsUnique()
                .HasDatabaseName("wider_state");
            modelBuilder
                .Entity<StoredEventRecord>()
                .HasIndex(row => new
                {
                    row.StreamId,
                    row.StreamVersion,
                    row.EventName,
                })
                .IsUnique()
                .HasDatabaseName("wider_position");
        }
    }

    // Names of 80 characters, which PostgreSQL cuts to 63 bytes.
    private sealed class LongNamesDatabase(DbContextOptions<LedgerDatabase> options)
        : StateIndexDatabase(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.Entity<LedgerStream>().HasKey(row => row.Id).HasName(Long('h'));
            modelBuilder
                .Entity<StoredEventRecord>()
                .HasIndex(row => new { row.StreamId, row.StreamVersion })
                .HasDatabaseName(Long('p'));
            var balance = modelBuilder.Entity<BalanceRow>();
            balance.HasKey(row => row.LedgerId).HasName(Long('s'));
            balance.HasIndex(row => row.RecordedAt).HasDatabaseName(Long('i'));

            static string Long(char letter) => new(letter, 80);
        }
    }

    // The header's key in another schema has the name of the application's index.
    private sealed class SharedNameDatabase(DbContextOptions<LedgerDatabase> options)
        : StateIndexDatabase(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            var stream = modelBuilder.Entity<LedgerStream>();
            stream.ToTable("accounts", "books").HasKey(row => row.Id).HasName("one_active");
        }
    }

    private sealed class OtherWriter(Func<Task> write) : SaveChangesInterceptor
    {
        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            await write();
            return result;
        }
    }
}
