using System.Text.Json;
using Gloaming.EventSourcing.EntityFrameworkCore;
using Gloaming.EventSourcing.EventStoreBehaviour;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using static Gloaming.EventSourcing.EventStoreBehaviour.RebuildConsumer;

namespace Gloaming.EventSourcing.Postgres.Tests;

// The documented limit that a query filter on the stream header also hides the stream from the
// store, and the README's remedy: the store sees the flag and the aggregate refuses.
public sealed class HiddenStreamTests(PostgreSqlFixture postgres)
{
    private const int AttemptLimit = 5;

    private readonly PostgreSqlDatabase _provider = new(postgres);

    // The limit, not the wish: the counter ends this loop, nothing the store or the classifier says.
    [Fact]
    public async Task ArchivedStream_HiddenFromTheStore_IsAStreamConflictOnEveryAttempt()
    {
        var (connection, id) = await ArchivedAsync();

        int attempts = 0;
        bool saved = false;
        while (!saved && attempts < AttemptLimit)
        {
            attempts++;
            saved = await TryMoveAsync(connection, id, hidesArchived: true);
        }

        Assert.False(saved);
        Assert.Equal(AttemptLimit, attempts);
    }

    [Fact]
    public async Task ArchivedStream_VisibleToTheStore_IsRefusedByTheAggregate()
    {
        var (connection, id) = await ArchivedAsync();

        await Assert.ThrowsAsync<ArchivedException>(() =>
            TryMoveAsync(connection, id, hidesArchived: false)
        );
    }

    // The documented reaction to a lost race: a fresh context, reload and decide again on true.
    private async Task<bool> TryMoveAsync(string connection, Guid id, bool hidesArchived)
    {
        await using var database = Open(connection, hidesArchived);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        var store = new AccountStore(database);
        var account = await store.GetForWritingAsync(id, cancellationToken: Token)
            ?? new Account(id, 0, null, false);
        account.Move(1);
        await store.AppendAsync(account, Token);
        try
        {
            await database.SaveChangesAsync(Token);
        }
        catch (DbUpdateException failure) when (EventStreamConflicts.IsStreamConflict(failure))
        {
            return false;
        }

        await transaction.CommitAsync(Token);
        return true;
    }

    private async Task<(string Connection, Guid Id)> ArchivedAsync()
    {
        string connection = await _provider.CreateDatabaseAsync(Token);
        Guid id = Guid.NewGuid();
        await using var database = Open(connection, hidesArchived: false);
        await database.Database.EnsureCreatedAsync(Token);
        Assert.True(await TryMoveAsync(connection, id, hidesArchived: true));
        await database
            .Set<AccountStream>()
            .ExecuteUpdateAsync(update => update.SetProperty(row => row.IsArchived, true), Token);
        return (connection, id);
    }

    private AccountDatabase Open(string connection, bool hidesArchived) =>
        new(
            _provider.Use(new DbContextOptionsBuilder<AccountDatabase>(), connection).Options,
            hidesArchived
        );

    private sealed class AccountStream : IEventStreamRecord
    {
        public Guid Id { get; set; }
        public string StreamType { get; set; } = null!;
        public long Version { get; set; }
        public Guid ConcurrencyStamp { get; set; }
        public DateTimeOffset CreatedAt { get; set; }
        public DateTimeOffset UpdatedAt { get; set; }
        public bool IsArchived { get; set; }
    }

    private sealed class AccountDatabase(
        DbContextOptions<AccountDatabase> options,
        bool hidesArchived
    ) : DbContext(options)
    {
        private bool HidesArchived { get; } = hidesArchived;

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.ConfigureEventSourcingStorage<AccountStream, StoredEventRecord>();
            modelBuilder
                .Entity<AccountStream>()
                .HasQueryFilter(row => !HidesArchived || !row.IsArchived);
        }
    }

    private sealed class ArchivedException : InvalidOperationException;

    private sealed class Account(Guid id, long version, Balance? state, bool archived)
        : EventSourcedAggregate<Balance, Movement>(id, version, state)
    {
        public void Move(int amount)
        {
            if (archived)
                throw new ArchivedException();

            ApplyChanges([new(amount)]);
        }

        protected override Balance Evolve(Balance? state, IReadOnlyList<Movement> events) =>
            new((state?.Amount ?? 0) + events.Sum(item => item.Amount));

        protected override void ValidateCandidate(Balance candidate) { }
    }

    private sealed class AccountStore(AccountDatabase database)
        : EventStore<Account, Movement, AccountStream, StoredEventRecord>(
            database,
            new AccountEvents(),
            TimeProvider.System
        )
    {
        private readonly AccountHistory _history = new(database);

        protected override AccountStream CreateStream(Guid id) => new();

        protected override async Task<Account> LoadAggregateAsync(
            AccountStream stream,
            CancellationToken cancellationToken
        )
        {
            var events = await _history.ReadAsync(stream, cancellationToken: cancellationToken);
            return new(
                stream.Id,
                stream.Version,
                Ledger.Fold(events.Select(item => item.Event)),
                stream.IsArchived
            );
        }
    }

    private sealed class AccountEvents
        : EventRecordMapping<Movement, AccountStream, StoredEventRecord>
    {
        public override string StreamType => "account";

        public override StoredEventRecord ToRow(Movement @event, AccountStream observedStream) =>
            new()
            {
                EventName = "movement",
                SchemaVersion = 1,
                Payload = JsonSerializer.SerializeToElement(@event),
            };
    }

    private sealed class AccountHistory(AccountDatabase database)
        : EventHistoryReader<Movement, AccountStream, StoredEventRecord>(database, "account")
    {
        protected override Movement DecodeEvent(StoredEventRecord record) =>
            record.Payload.Deserialize<Movement>()!;
    }
}
