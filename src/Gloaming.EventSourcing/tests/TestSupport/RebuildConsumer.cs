using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Gloaming.EntityFrameworkCore;
using Gloaming.EventSourcing.EntityFrameworkCore;
using Gloaming.Json;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.EventSourcing.TestSupport;

// Deliberately tenant-free, direct JSON, no Wholesale/codec dependency.
[SuppressMessage(
    "Naming",
    "CA1711",
    Justification = "The consumer names its event-stream header record."
)]
public sealed class LedgerStream : IEventStreamRecord
{
    public Guid Id { get; set; }
    public string StreamType { get; set; } = null!;
    public long Version { get; set; }
    public Guid ConcurrencyStamp { get; set; } = Guid.NewGuid();

    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

// The inline key name is consumer-selected; the library resolves it from the mapped foreign key.
public sealed class BalanceRow : IInlineStateRecord
{
    public Guid LedgerId { get; set; }
    public long Version { get; set; }
    public DateTimeOffset RecordedAt { get; set; }
    public JsonElement State { get; set; }
}

// The options carry the database (UseLedger), so pooled and container-built contexts keep EF's
// single-options constructor. The JSON columns are the consumer's mapping for that database.
public class LedgerDatabase : DbContext
{
    private readonly TestDatabase provider;

    public LedgerDatabase(DbContextOptions<LedgerDatabase> options)
        : this((DbContextOptions)options) { }

    // A derived context maps the same tables with its own events-table payload budget.
    protected LedgerDatabase(DbContextOptions options)
        : base(options) => provider = LedgerOptions.Provider(options);

    protected virtual int MaximumPayloadBytes => JsonAdmission.DefaultMaximumBytes;

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        var model = modelBuilder;
        model.ConfigureEventSourcingStorage<LedgerStream, StoredEventRecord>(
            new() { Schema = "ledger", MaximumPayloadBytes = MaximumPayloadBytes }
        );
        provider.MapJson(model.Entity<StoredEventRecord>().Property(row => row.Payload));
        var balance = model.Entity<BalanceRow>();
        balance.ToTable("balances", "ledger");
        balance.HasKey(row => row.LedgerId);
        balance
            .HasOne<LedgerStream>()
            .WithMany()
            .HasForeignKey(row => row.LedgerId)
            .OnDelete(DeleteBehavior.Restrict);
        balance.Property(row => row.Version).IsConcurrencyToken().ValueGeneratedNever();
        provider.MapJson(balance.Property(row => row.State));
        model.ConfigureRequiredInlineState<LedgerStream, StoredEventRecord, BalanceRow>("ledger");
    }

    // How many full change scans the last save ran: the save coordinator's one, plus EF's own
    // pass when automatic detection is on.
    public int SaveDetections { get; private set; }

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        SaveDetections = 0;
        ChangeTracker.DetectingAllChanges += CountDetection;
        try
        {
            return base.SaveChanges(acceptAllChangesOnSuccess);
        }
        finally
        {
            ChangeTracker.DetectingAllChanges -= CountDetection;
        }
    }

    public override async Task<int> SaveChangesAsync(
        bool acceptAllChangesOnSuccess,
        CancellationToken cancellationToken = default
    )
    {
        SaveDetections = 0;
        ChangeTracker.DetectingAllChanges += CountDetection;
        try
        {
            return await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
        }
        finally
        {
            ChangeTracker.DetectingAllChanges -= CountDetection;
        }
    }

    private void CountDetection(object? sender, DetectChangesEventArgs e) => SaveDetections++;
}

public sealed record Movement(int Amount);

public sealed record Balance(int Amount);

public sealed class Ledger(Guid id, long version, Balance? state)
    : EventSourcedAggregate<Balance, Movement>(id, version, state)
{
    public static Ledger Create(Guid id)
    {
        var ledger = new Ledger(id, 0, null);
        ledger.Move(10);
        return ledger;
    }

    public void Move(int amount) => ApplyChanges([new(amount)]);

    public static Balance Fold(IEnumerable<Movement> events) =>
        new(events.Sum(item => item.Amount));

    protected override Balance Evolve(Balance? state, IReadOnlyList<Movement> events) =>
        new((state?.Amount ?? 0) + events.Sum(item => item.Amount));

    protected override void ValidateCandidate(Balance candidate)
    {
        if (candidate.Amount < 0)
            throw new InvalidOperationException("Insufficient balance.");
    }
}

public sealed class LedgerStore : EventStore<Ledger, Movement, LedgerStream, StoredEventRecord>
{
    public LedgerStore(
        LedgerDatabase database,
        bool failCandidate = false,
        TimeProvider? clock = null
    )
        : base(database, new Records(), clock ?? new FrozenClock())
    {
        ConfigureInlineState(new LedgerStateMapping(failCandidate));
    }

    protected override LedgerStream CreateStream(Guid id) => new();

    private sealed class Records : EventRecordMapping<Movement, LedgerStream, StoredEventRecord>
    {
        public override string StreamType => "ledger";

        public override StoredEventRecord ToRow(Movement @event, LedgerStream observedStream) =>
            new()
            {
                EventName = "movement",
                SchemaVersion = 1,
                Payload = JsonSerializer.SerializeToElement(@event),
            };
    }

    private sealed class FrozenClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    }
}

public sealed class LedgerStateMapping(bool fail = false)
    : AggregateStateMapping<Ledger, BalanceRow>
{
    public override Ledger ToAggregate(BalanceRow state) =>
        new(state.LedgerId, state.Version, state.State.Deserialize<Balance>()!);

    public override BalanceRow ToRow(Ledger aggregate) =>
        fail
            ? throw new InvalidOperationException("Candidate failure.")
            : new() { State = JsonSerializer.SerializeToElement(aggregate.State) };
}

public sealed class LedgerHistoryReader(LedgerDatabase database)
    : EventHistoryReader<Movement, LedgerStream, StoredEventRecord>(database, "ledger")
{
    protected override Movement DecodeEvent(StoredEventRecord record) =>
        record.EventName == "movement" && record.SchemaVersion == 1
            ? record.Payload.Deserialize<Movement>()!
            : throw new InvalidDataException("Unknown schema.");
}

// Deliberately violates the read contract to retain independent rebuilder-boundary proofs.
public sealed class FaultyLedgerHistoryReader(
    IEventHistoryReader<Movement, LedgerStream> reader,
    string? fault
) : IEventHistoryReader<Movement, LedgerStream>
{
    public async Task<IReadOnlyList<ReplayedEvent<Movement>>> ReadAsync(
        LedgerStream observedStream,
        long? throughVersion = null,
        CancellationToken cancellationToken = default
    )
    {
        var events = (
            await reader.ReadAsync(observedStream, throughVersion, cancellationToken)
        ).ToList();
        if (fault == "gap")
            events.RemoveAt(0);
        if (fault == "order")
            events.Reverse();
        if (fault == "duplicate")
            events[1] = events[0];
        if (fault == "regression")
            events[0] = events[0] with { RecordedAt = events[1].RecordedAt.AddTicks(1) };
        if (fault == "tail")
            events.RemoveAt(events.Count - 1);
        if (fault == "extra")
            events.Add(events[^1] with { StreamVersion = events[^1].StreamVersion + 1 });
        if (fault == "time")
            events[0] = events[0] with { RecordedAt = observedStream.CreatedAt.AddMinutes(-1) };
        if (fault == "offset")
            events[0] = events[0] with
            {
                RecordedAt = events[0].RecordedAt.ToOffset(TimeSpan.FromHours(1)),
            };
        if (fault == "null")
            events[0] = events[0] with { Event = null! };
        return events;
    }
}

public sealed class LedgerRebuilder(
    LedgerDatabase database,
    string? fault = null,
    bool failCandidate = false
)
    : AggregateRebuilder<Ledger, Movement, LedgerStream, BalanceRow>(
        database,
        "ledger",
        new LedgerStateMapping(failCandidate),
        new FaultyLedgerHistoryReader(new LedgerHistoryReader(database), fault)
    )
{
    protected override Ledger Rehydrate(LedgerStream header, IReadOnlyList<Movement> events)
    {
        var aggregate = new Ledger(
            fault == "identity" ? Guid.NewGuid() : header.Id,
            fault == "version" ? header.Version - 1 : header.Version,
            Ledger.Fold(events)
        );
        if (fault == "pending")
            aggregate.Move(1);
        return aggregate;
    }
}

public static class RebuildConsumer
{
    public static CancellationToken Token => TestContext.Current.CancellationToken;

    // The event-stream guard resolves no scoped service, so one provider serves every context.
    private static readonly ServiceProvider Capabilities = new ServiceCollection()
        .AddEventStreamValidation<LedgerDatabase>()
        .BuildServiceProvider();

    // Each context gets its own options, and so its own save coordinator.
    public static LedgerDatabase Open(
        TestDatabase provider,
        string connection,
        DbCommandInterceptor? commands = null
    )
    {
        var options = new DbContextOptionsBuilder<LedgerDatabase>()
            .UseLedger(provider, connection)
            .ConfigureGloamingCapabilities<LedgerDatabase>(Capabilities);
        if (commands is not null)
            options.AddInterceptors(commands);
        return new(options.Options);
    }

    public static async Task<(string Connection, Guid Id)> SeedAsync(TestDatabase provider)
    {
        string connection = await provider.CreateDatabaseAsync(Token);
        Guid id = Guid.NewGuid();
        await using var database = Open(provider, connection);
        await database.Database.EnsureCreatedAsync(Token);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        var store = new LedgerStore(database);
        Assert.Null(await store.GetForWritingAsync(id, cancellationToken: Token));
        var aggregate = Ledger.Create(id);
        aggregate.Move(5);
        await store.AppendAsync(aggregate, Token);
        await database.SaveChangesAsync(Token);
        await transaction.CommitAsync(Token);
        return (connection, id);
    }

    // Runs hand-written SQL outside EF; each statement runs in its own batch.
    public static async Task ExecuteAsync(
        TestDatabase provider,
        string connection,
        params IEnumerable<string> statements
    )
    {
        await using var database = provider.Connect(connection);
        await database.OpenAsync(Token);
        foreach (string sql in statements)
        {
            await using var command = database.CreateCommand();
            command.CommandText = sql;
            await command.ExecuteNonQueryAsync(Token);
        }
    }

    // A quoted ledger table, as hand-written SQL names it.
    public static string LedgerTable(TestDatabase provider, string table) =>
        provider.Table("ledger", table);

    // Hand-written damage to the inline state, outside EF and its save guard.
    public static string SetStateSql(TestDatabase provider, string json) =>
        $"UPDATE {LedgerTable(provider, "balances")} SET {provider.Quote("State")} = '{json}'";

    public static string SetStateVersionSql(TestDatabase provider, long version) =>
        $"UPDATE {LedgerTable(provider, "balances")} SET {provider.Quote("Version")} = {version}";

    public static string DeleteStateSql(TestDatabase provider) =>
        $"DELETE FROM {LedgerTable(provider, "balances")}";

    public static async Task AssertCommittedAsync(
        TestDatabase provider,
        string connection,
        Guid id,
        int amount = 15,
        long version = 2
    )
    {
        await using var database = Open(provider, connection);
        var header = await database.Set<LedgerStream>().SingleAsync(row => row.Id == id, Token);
        var balance = await database
            .Set<BalanceRow>()
            .SingleAsync(row => row.LedgerId == id, Token);
        Assert.Equal(version, header.Version);
        Assert.Equal(header.Version, balance.Version);
        Assert.Equal(header.UpdatedAt, balance.RecordedAt);
        Assert.Equal(amount, balance.State.Deserialize<Balance>()!.Amount);
        Assert.Equal(
            version,
            await database.Set<StoredEventRecord>().LongCountAsync(row => row.StreamId == id, Token)
        );
    }

    // On a single-writer database an open transaction holds the write lock from BEGIN, so a
    // competing writer cannot even begin: its BEGIN times out on the lock.
    public static async Task AssertCompetitorCannotBeginAsync(
        TestDatabase provider,
        string connection
    )
    {
        Assert.True(provider.SingleWriter);
        await using var competitor = Open(provider, provider.WithWriterWait(connection, 1));
        var refused = await Assert.ThrowsAnyAsync<DbException>(() =>
            competitor.Database.BeginTransactionAsync(Token)
        );
        Assert.True(provider.IsWriterExcluded(refused), refused.ToString());
    }

    // An identifier as the context's EF provider renders it in the SQL it generates.
    public static string Generated(DbContext database, string identifier, string? schema = null) =>
        database.GetService<ISqlGenerationHelper>().DelimitIdentifier(identifier, schema);

    // A failed save's entries and inner exception chain, with each DbException's SqlState, as
    // evidence when a classification proof fails.
    public static string Chain(Exception failure)
    {
        ArgumentNullException.ThrowIfNull(failure);

        var lines = new List<string>();
        if (failure is DbUpdateException save)
            lines.Add(
                "Entries: "
                    + string.Join(", ", save.Entries.Select(entry => entry.Metadata.ClrType.Name))
            );

        for (Exception? item = failure; item is not null; item = item.InnerException)
            lines.Add(
                item is DbException native
                    ? $"{item.GetType().FullName} SqlState={native.SqlState ?? "null"}: {item.Message}"
                    : $"{item.GetType().FullName}: {item.Message}"
            );

        return string.Join(Environment.NewLine, lines);
    }
}

// Carries the provider harness on a ledger context's options. It changes no EF service.
public sealed class LedgerOptions(TestDatabase provider) : IDbContextOptionsExtension
{
    private readonly TestDatabase harness = provider;

    private DbContextOptionsExtensionInfo? info;

    public DbContextOptionsExtensionInfo Info => info ??= new ExtensionInfo(this);

    public void ApplyServices(IServiceCollection services) { }

    public void Validate(IDbContextOptions options) { }

    public static TestDatabase Provider(DbContextOptions options) =>
        options.FindExtension<LedgerOptions>()?.harness
        ?? throw new InvalidOperationException("Open the ledger context with UseLedger.");

    private sealed class ExtensionInfo(IDbContextOptionsExtension extension)
        : DbContextOptionsExtensionInfo(extension)
    {
        public override bool IsDatabaseProvider => false;

        public override string LogFragment => string.Empty;

        public override int GetServiceProviderHashCode() => 0;

        public override bool ShouldUseSameServiceProvider(DbContextOptionsExtensionInfo other) =>
            other is ExtensionInfo;

        public override void PopulateDebugInfo(IDictionary<string, string> debugInfo) { }
    }
}

public static class LedgerOptionsExtensions
{
    // Selects the database and records its harness for the ledger model's JSON mapping.
    public static DbContextOptionsBuilder UseLedger(
        this DbContextOptionsBuilder options,
        TestDatabase provider,
        string connection
    )
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(provider);

        provider.Use(options, connection);
        ((IDbContextOptionsBuilderInfrastructure)options).AddOrUpdateExtension(
            new LedgerOptions(provider)
        );
        return options;
    }

    public static DbContextOptionsBuilder<LedgerDatabase> UseLedger(
        this DbContextOptionsBuilder<LedgerDatabase> options,
        TestDatabase provider,
        string connection
    )
    {
        UseLedger((DbContextOptionsBuilder)options, provider, connection);
        return options;
    }
}

public sealed class CommandTrace : DbCommandInterceptor
{
    public List<string> Commands { get; } = [];

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<DbDataReader> result,
        CancellationToken cancellationToken = default
    )
    {
        Commands.Add(command.CommandText);
        return ValueTask.FromResult(result);
    }
}
