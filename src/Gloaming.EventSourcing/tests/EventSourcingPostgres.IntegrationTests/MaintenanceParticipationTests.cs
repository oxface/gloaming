using System.Data.Common;
using Gloaming.EntityFrameworkCore;
using Gloaming.EventSourcing.EntityFrameworkCore;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using static Gloaming.EventSourcing.Postgres.IntegrationTests.RebuildConsumer;

namespace Gloaming.EventSourcing.Postgres.IntegrationTests;

public sealed class MaintenanceParticipationTests(PostgreSqlFixture postgres)
    : IClassFixture<PostgreSqlFixture>
{
    private const string Latched =
        "Dispose failed event-sourcing maintenance operation state before recovery.";
    private const string LatchedStaging =
        "Dispose failed or replaced event-sourcing maintenance operation state.";
    private const string Disconnected =
        "Use the original active native transaction for event-sourcing maintenance operations.";
    private const string Replaced =
        "Save event-sourcing maintenance proposals in their original native transaction.";

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task AppendCannotOmitAnAdvancedTimestampThroughOriginalValues(
        bool asynchronous,
        bool header
    )
    {
        var (connection, id) = await SeedAsync(postgres);
        await using (var database = Open(connection))
        {
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            var store = new LedgerStore(database, clock: new LaterClock());
            var ledger = (await store.GetForWritingAsync(id, cancellationToken: Token))!;
            ledger.Move(5);
            await store.AppendAsync(ledger, Token);
            if (header)
            {
                var entry = database.ChangeTracker.Entries<LedgerStream>().Single();
                entry.Property(row => row.UpdatedAt).OriginalValue = entry.Entity.UpdatedAt;
                entry.Property(row => row.UpdatedAt).IsModified = false;
                Assert.Equal(new LaterClock().GetUtcNow(), entry.Entity.UpdatedAt);
                Assert.False(entry.Property(row => row.UpdatedAt).IsModified);
            }
            else
            {
                var entry = database.ChangeTracker.Entries<BalanceRow>().Single();
                entry.Property(row => row.RecordedAt).OriginalValue = entry.Entity.RecordedAt;
                entry.Property(row => row.RecordedAt).IsModified = false;
                Assert.Equal(new LaterClock().GetUtcNow(), entry.Entity.RecordedAt);
                Assert.False(entry.Property(row => row.RecordedAt).IsModified);
            }

            if (asynchronous)
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    database.SaveChangesAsync(Token)
                );
            else
                Assert.Throws<InvalidOperationException>(() => database.SaveChanges());
        }

        await AssertCommittedAsync(connection, id);
    }

    private sealed class LaterClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 1, 2, 0, 0, 0, TimeSpan.Zero);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RegisteredAppendTimestampReadsAreAsyncAndCancellable(bool cancelRead)
    {
        var (connection, id) = await SeedAsync(postgres);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var commands = new AsyncReads();
        var services = new ServiceCollection();
        services.AddEventStreamValidation<LedgerDatabase>();
        services.AddDbContext<LedgerDatabase>(
            (dependencies, options) =>
                options
                    .UseNpgsql(connection)
                    .AddInterceptors(commands)
                    .ConfigureGloamingCapabilities<LedgerDatabase>(dependencies)
        );
        services.AddScoped(dependencies => new LedgerDatabase(
            dependencies.GetRequiredService<DbContextOptions<LedgerDatabase>>(),
            useCoordinator: true
        ));
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<LedgerDatabase>();
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        // The existing timestamp is valid: an equal-time append needs no timestamp UPDATE.
        var store = new LedgerStore(database);
        var ledger = (await store.GetForWritingAsync(id, cancellationToken: Token))!;
        ledger.Move(5);
        await store.AppendAsync(ledger, Token);
        database.ChangeTracker.DetectChanges();
        commands.Observe = true;
        commands.CancelRead = cancelRead ? cancellation.Cancel : null;
        if (cancelRead)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                database.SaveChangesAsync(cancellation.Token)
            );
            await transaction.RollbackAsync(Token);
        }
        else
        {
            await database.SaveChangesAsync(cancellation.Token);
            await transaction.CommitAsync(Token);
        }

        Assert.True(commands.ReadCount > 0);
        await AssertCommittedAsync(connection, id, cancelRead ? 15 : 20, cancelRead ? 2 : 3);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SavingRejectsOriginalValueChangesThatOmitReconstructedState(bool asynchronous)
    {
        var (connection, id) = await BehindAndCorruptAsync();
        await using var database = Open(connection);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        await new LedgerRebuilder(database).RebuildAsync(id, Token);
        var state = database.ChangeTracker.Entries<BalanceRow>().Single();
        state.Property(row => row.State).OriginalValue = state.Entity.State;
        state.Property(row => row.State).IsModified = false;

        if (asynchronous)
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                database.SaveChangesAsync(Token)
            );
        else
            Assert.Throws<InvalidOperationException>(() => database.SaveChanges());

        await transaction.RollbackAsync(Token);
        await AssertUnrepairedAsync(connection, missing: false);
        await AssertFreshRepairAsync(connection, id);
    }

    [Fact]
    public async Task RegenerationRejectsOriginalValueChangesWithoutReportingCompletion()
    {
        var (connection, id) = await BehindAndCorruptAsync();
        var services = new ServiceCollection();
        services.AddDbContext<LedgerDatabase>(options => options.UseNpgsql(connection));
        services.AddScoped<IAggregateRebuilder<Ledger>, OmittedState>();
        await using var provider = services.BuildServiceProvider();
        var executor = new AggregateRegenerator<Ledger, LedgerDatabase>(
            provider.GetRequiredService<IServiceScopeFactory>()
        );

        var result = await executor.RegenerateAsync(id, new(), cancellationToken: Token);

        Assert.Equal(AggregateRegenerationStatus.Failed, result.Status);
        Assert.IsType<InvalidOperationException>(result.Error);
        await AssertUnrepairedAsync(connection, missing: false);
        await AssertFreshRepairAsync(connection, id);
    }

    private async Task<(string Connection, Guid Id)> BehindAndCorruptAsync()
    {
        var seeded = await SeedAsync(postgres);
        await ExecuteAsync(
            seeded.Connection,
            "UPDATE ledger.balances SET \"Version\" = 1, \"State\" = '[]'"
        );
        return seeded;
    }

    private static async Task AssertFreshRepairAsync(string connection, Guid id)
    {
        await using var database = Open(connection);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        await new LedgerRebuilder(database).RebuildAsync(id, Token);
        await database.SaveChangesAsync(Token);
        await transaction.CommitAsync(Token);
        await AssertCommittedAsync(connection, id);
    }

    private sealed class OmittedState(LedgerDatabase database) : IAggregateRebuilder<Ledger>
    {
        public async Task<AggregateRebuildResult?> RebuildAsync(
            Guid id,
            CancellationToken cancellationToken = default
        )
        {
            var result = await new LedgerRebuilder(database).RebuildAsync(id, cancellationToken);
            var state = database.ChangeTracker.Entries<BalanceRow>().Single();
            state.Property(row => row.State).OriginalValue = state.Entity.State;
            state.Property(row => row.State).IsModified = false;
            return result;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RegenerationRejectsPrematureAcceptanceWithoutReportingCompletion(bool missing)
    {
        var (connection, id) = await DamagedAsync(missing);
        var services = new ServiceCollection();
        services.AddDbContext<LedgerDatabase>(options => options.UseNpgsql(connection));
        services.AddScoped<IAggregateRebuilder<Ledger>, PrematureAcceptance>();
        await using var provider = services.BuildServiceProvider();
        var executor = new AggregateRegenerator<Ledger, LedgerDatabase>(
            provider.GetRequiredService<IServiceScopeFactory>()
        );

        var result = await executor.RegenerateAsync(id, new(), cancellationToken: Token);

        Assert.Equal(AggregateRegenerationStatus.Failed, result.Status);
        Assert.IsType<InvalidOperationException>(result.Error);
        await AssertUnrepairedAsync(connection, missing);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public async Task SavingRejectsSuppressionOfEitherMaintenanceParticipant(
        bool missing,
        bool asynchronous,
        bool suppressHeader
    )
    {
        var (connection, id) = await DamagedAsync(missing);
        await using var database = Open(connection);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        await new LedgerRebuilder(database).RebuildAsync(id, Token);
        object participant = suppressHeader
            ? database.ChangeTracker.Entries<LedgerStream>().Single().Entity
            : database.ChangeTracker.Entries<BalanceRow>().Single().Entity;
        database.Entry(participant).State = EntityState.Unchanged;

        if (asynchronous)
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                database.SaveChangesAsync(Token)
            );
        else
            Assert.Throws<InvalidOperationException>(() => database.SaveChanges());

        await transaction.RollbackAsync(Token);
        await AssertUnrepairedAsync(connection, missing);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task SavingRejectsRepairUndoneByNativeSavepoint(bool missing, bool asynchronous)
    {
        var (connection, id) = await DamagedAsync(missing);
        await using var database = Open(connection);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        await transaction.CreateSavepointAsync("before_repair", Token);
        await new LedgerRebuilder(database).RebuildAsync(id, Token);
        await SaveAsync(database, asynchronous);
        await transaction.RollbackToSavepointAsync("before_repair", Token);

        if (asynchronous)
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                database.SaveChangesAsync(Token)
            );
        else
            Assert.Throws<InvalidOperationException>(() => database.SaveChanges());

        await transaction.RollbackAsync(Token);
        await AssertUnrepairedAsync(connection, missing);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task StoredRepairAllowsLaterSavesAfterNativeAcceptance(
        bool asynchronous,
        bool acceptAllChangesOnSuccess
    )
    {
        var (connection, id) = await DamagedAsync(false);
        await using var database = Open(connection);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        await new LedgerRebuilder(database).RebuildAsync(id, Token);
        if (asynchronous)
            await database.SaveChangesAsync(acceptAllChangesOnSuccess, Token);
        else
            database.SaveChanges(acceptAllChangesOnSuccess);

        database.ChangeTracker.AcceptAllChanges();
        await SaveAsync(database, asynchronous);
        await transaction.CommitAsync(Token);
        await AssertCommittedAsync(connection, id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HealthyUnchangedInlineStateDoesNotPreventHeaderStampAdvancing(
        bool asynchronous
    )
    {
        var (connection, id) = await SeedAsync(postgres);
        await using var database = Open(connection);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        await new LedgerRebuilder(database).RebuildAsync(id, Token);
        var header = database.ChangeTracker.Entries<LedgerStream>().Single();
        var observedStamp = header.Property(row => row.ConcurrencyStamp).OriginalValue;
        // Its complete values already exist; only the new header stamp needs a write.
        database.ChangeTracker.Entries<BalanceRow>().Single().State = EntityState.Unchanged;

        await SaveAsync(database, asynchronous);
        await SaveAsync(database, asynchronous);
        await transaction.CommitAsync(Token);

        await using var verify = Open(connection);
        Assert.NotEqual(
            observedStamp,
            (await verify.Set<LedgerStream>().SingleAsync(Token)).ConcurrencyStamp
        );
        await AssertCommittedAsync(connection, id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RegisteredAsyncValidationUsesCancellableNativeReads(bool cancelRead)
    {
        var (connection, id) = await SeedAsync(postgres);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var commands = new AsyncReads();
        var services = new ServiceCollection();
        services.AddEventStreamValidation<LedgerDatabase>();
        services.AddDbContext<LedgerDatabase>(
            (dependencies, options) =>
                options
                    .UseNpgsql(connection)
                    .AddInterceptors(commands)
                    .ConfigureGloamingCapabilities<LedgerDatabase>(dependencies)
        );
        services.AddScoped(dependencies => new LedgerDatabase(
            dependencies.GetRequiredService<DbContextOptions<LedgerDatabase>>(),
            useCoordinator: true
        ));
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<LedgerDatabase>();
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        await new LedgerRebuilder(database).RebuildAsync(id, Token);
        database.ChangeTracker.Entries<BalanceRow>().Single().State = EntityState.Unchanged;
        commands.Observe = true;
        commands.CancelRead = cancelRead ? cancellation.Cancel : null;

        if (cancelRead)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                database.SaveChangesAsync(cancellation.Token)
            );
            await transaction.RollbackAsync(Token);
        }
        else
        {
            await database.SaveChangesAsync(cancellation.Token);
            await database.SaveChangesAsync(cancellation.Token);
            await transaction.CommitAsync(Token);
        }

        Assert.True(commands.ReadCount > 0);
        await AssertCommittedAsync(connection, id);
    }

    // The save coordinator rejects every save after a failed one, so only the explicit guard
    // reaches the maintenance latch on a second save in the same lease.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFailedValidationRejectsALaterSaveInTheSameLease(bool asynchronous)
    {
        var (connection, id) = await DamagedAsync(false);
        await using var database = Open(connection);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        await new LedgerRebuilder(database).RebuildAsync(id, Token);
        // An unrelated tracked row breaks the whole-tracker rule.
        var unrelated = await database.Set<StoredEventRecord>().FirstAsync(Token);
        Assert.Equal(
            "Save the exact maintenance header/state in its original transaction.",
            await RejectedAsync(database, asynchronous)
        );

        // Removing the fault doesn't restore the lease; recovery starts from a fresh context.
        database.Entry(unrelated).State = EntityState.Detached;
        Assert.Equal(Latched, await RejectedAsync(database, asynchronous));

        await transaction.RollbackAsync(Token);
        await AssertUnrepairedAsync(connection, missing: false);
        await AssertFreshRepairAsync(connection, id);
    }

    [Fact]
    public async Task AChangeDetectionFailureDoesNotLatchAnOrdinaryLease()
    {
        var (connection, id) = await SeedAsync(postgres);
        await using var database = Open(connection);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        var store = new LedgerStore(database);
        var ledger = (await store.GetForWritingAsync(id, cancellationToken: Token))!;
        ledger.Move(1);
        await store.AppendAsync(ledger, Token);
        var state = database.ChangeTracker.Entries<BalanceRow>().Single().Entity;

        // EF refuses a changed key while detecting changes, before the maintenance checks.
        state.LedgerId = Guid.NewGuid();
        Assert.Throws<InvalidOperationException>(() => database.SaveChanges());
        state.LedgerId = id;
        database.SaveChanges();

        await transaction.CommitAsync(Token);
        await AssertCommittedAsync(connection, id, 16, 3);
    }

    [Theory]
    [InlineData(false, "sync")]
    [InlineData(false, "async")]
    [InlineData(false, "registered")]
    [InlineData(true, "sync")]
    [InlineData(true, "async")]
    [InlineData(true, "registered")]
    public async Task AFailedRebuildRejectsALaterSaveInTheSameLease(bool append, string guard)
    {
        var (connection, id) = append ? await SeedAsync(postgres) : await DamagedAsync(false);
        await using var guarded = Guarded.Open(connection, guard);
        var database = guarded.Database;
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        if (append)
        {
            // The failed replay staged nothing, yet an ordinary append in its lease is rejected.
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                new LedgerRebuilder(database, "identity").RebuildAsync(id, Token)
            );
            var store = new LedgerStore(database);
            var ledger = (await store.GetForWritingAsync(id, cancellationToken: Token))!;
            ledger.Move(1);
            await store.AppendAsync(ledger, Token);
        }
        else
        {
            // A second rebuild fails, so the first one's staged repair can't be saved.
            await new LedgerRebuilder(database).RebuildAsync(id, Token);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                new LedgerRebuilder(database).RebuildAsync(id, Token)
            );
        }

        Assert.Equal(Latched, await RejectedAsync(database, guard));
        await transaction.RollbackAsync(Token);
        if (append)
            await AssertCommittedAsync(connection, id);
        else
            await AssertUnrepairedAsync(connection, missing: false);
    }

    // EF's wrapper stays current when its native transaction ends underneath it.
    [Theory]
    [InlineData("close")]
    [InlineData("commit")]
    [InlineData("rollback")]
    [InlineData("dispose")]
    public async Task RebuildingRequiresAnActiveNativeTransaction(string ending)
    {
        var (connection, id) = await DamagedAsync(false);
        var commands = new CommandTrace();
        await using var database = Open(connection, commands);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        await EndNativelyAsync(database, ending);
        Assert.Same(transaction, database.Database.CurrentTransaction);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new LedgerRebuilder(database).RebuildAsync(id, Token)
        );

        Assert.Equal(Disconnected, error.Message);
        Assert.Empty(commands.Commands);
        Assert.Empty(database.ChangeTracker.Entries());
        Assert.Equal(
            LatchedStaging,
            (
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    new LedgerRebuilder(database).RebuildAsync(id, Token)
                )
            ).Message
        );
        await AssertUnrepairedAsync(connection, missing: false);
    }

    // A rebuild pins its transaction before it reads, even when it then finds no stream, and a
    // rebuild refused for lack of a transaction latches. Either way a later rebuild in another
    // transaction of the same context lease fails, so recovery starts from a fresh context.
    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task ALaterRebuildInAnotherTransactionOfTheLeaseIsRejected(
        bool notFound,
        bool asynchronous
    )
    {
        var (connection, id) = await SeedAsync(postgres);
        await using var database = Open(connection);
        Exception? refused = null;
        if (notFound)
        {
            await using var first = await database.Database.BeginTransactionAsync(Token);
            Assert.Null(await new LedgerRebuilder(database).RebuildAsync(Guid.NewGuid(), Token));
            await first.CommitAsync(Token);
        }
        else
            refused = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                new LedgerRebuilder(database).RebuildAsync(id, Token)
            );

        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        Assert.Equal(
            notFound ? Replaced : LatchedStaging,
            (
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    new LedgerRebuilder(database).RebuildAsync(id, Token)
                )
            ).Message
        );

        // The lease is latched for later rebuilds and for an ordinary append.
        Assert.Equal(
            LatchedStaging,
            (
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    new LedgerRebuilder(database).RebuildAsync(id, Token)
                )
            ).Message
        );
        var store = new LedgerStore(database);
        var ledger = (await store.GetForWritingAsync(id, cancellationToken: Token))!;
        ledger.Move(1);
        await store.AppendAsync(ledger, Token);
        Assert.Equal(Latched, await RejectedAsync(database, asynchronous));
        // Check the refusal's message last; the rows above pin what the refusal leads to.
        if (refused is not null)
            Assert.Equal(Disconnected, refused.Message);

        await transaction.RollbackAsync(Token);
        await AssertCommittedAsync(connection, id);
    }

    [Theory]
    [MemberData(nameof(SaveEndings))]
    public async Task SavingRequiresTheOriginalActiveTransaction(string ending, string guard)
    {
        var (connection, id) = await DamagedAsync(false);
        await using var guarded = Guarded.Open(connection, guard);
        var database = guarded.Database;
        var original = await database.Database.BeginTransactionAsync(Token);
        await new LedgerRebuilder(database).RebuildAsync(id, Token);
        IDbContextTransaction? replacement = null;
        if (ending == "replace")
        {
            await original.CommitAsync(Token);
            await original.DisposeAsync();
            replacement = await database.Database.BeginTransactionAsync(Token);
        }
        else
            await EndNativelyAsync(database, ending);

        Assert.Equal(
            ending == "replace" ? Replaced : Disconnected,
            await RejectedAsync(database, guard)
        );

        await (replacement ?? original).DisposeAsync();
        await AssertUnrepairedAsync(connection, missing: false);
    }

    public static TheoryData<string, string> SaveEndings()
    {
        TheoryData<string, string> cases = [];
        foreach (string ending in new[] { "replace", "close", "commit", "rollback", "dispose" })
        foreach (string guard in new[] { "sync", "async", "registered" })
            cases.Add(ending, guard);

        return cases;
    }

    // Ends the native transaction underneath EF's wrapper, which stays current.
    private static async Task EndNativelyAsync(DbContext database, string ending)
    {
        var native = database.Database.CurrentTransaction!.GetDbTransaction();
        switch (ending)
        {
            case "close":
                await database.Database.GetDbConnection().CloseAsync();
                break;
            case "commit":
                await native.CommitAsync(Token);
                break;
            case "rollback":
                await native.RollbackAsync(Token);
                break;
            default:
                await native.DisposeAsync();
                break;
        }
    }

    // "sync" and "async" save through the explicit guard, which always reads synchronously;
    // "registered" saves asynchronously through the registered capability's async guard.
    private static async Task<string> RejectedAsync(LedgerDatabase database, string guard) =>
        (
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                SaveAsync(database, guard != "sync")
            )
        ).Message;

    private static Task<string> RejectedAsync(LedgerDatabase database, bool asynchronous) =>
        RejectedAsync(database, asynchronous ? "async" : "sync");

    private sealed class Guarded : IAsyncDisposable
    {
        private readonly ServiceProvider? provider;
        private readonly AsyncServiceScope? scope;

        private Guarded(
            LedgerDatabase database,
            ServiceProvider? provider,
            AsyncServiceScope? scope
        )
        {
            Database = database;
            this.provider = provider;
            this.scope = scope;
        }

        internal LedgerDatabase Database { get; }

        internal static Guarded Open(string connection, string guard)
        {
            if (guard != "registered")
                return new(RebuildConsumer.Open(connection), null, null);

            var services = new ServiceCollection();
            services.AddEventStreamValidation<LedgerDatabase>();
            services.AddDbContext<LedgerDatabase>(
                (dependencies, options) =>
                    options
                        .UseNpgsql(connection)
                        .ConfigureGloamingCapabilities<LedgerDatabase>(dependencies)
            );
            services.AddScoped(dependencies => new LedgerDatabase(
                dependencies.GetRequiredService<DbContextOptions<LedgerDatabase>>(),
                useCoordinator: true
            ));
            var provider = services.BuildServiceProvider();
            var scope = provider.CreateAsyncScope();
            return new(scope.ServiceProvider.GetRequiredService<LedgerDatabase>(), provider, scope);
        }

        public async ValueTask DisposeAsync()
        {
            if (scope is not { } created)
            {
                await Database.DisposeAsync();
                return;
            }

            await created.DisposeAsync();
            await provider!.DisposeAsync();
        }
    }

    private async Task<(string Connection, Guid Id)> DamagedAsync(bool missing)
    {
        var seeded = await SeedAsync(postgres);
        await ExecuteAsync(
            seeded.Connection,
            missing ? "DELETE FROM ledger.balances" : "UPDATE ledger.balances SET \"State\" = '[]'"
        );
        return seeded;
    }

    private static async Task AssertUnrepairedAsync(string connection, bool missing)
    {
        await using var verify = Open(connection);
        var row = await verify.Set<BalanceRow>().SingleOrDefaultAsync(Token);
        if (missing)
            Assert.Null(row);
        else
            Assert.Equal("[]", Assert.IsType<BalanceRow>(row).State.GetRawText());
    }

    private static Task SaveAsync(LedgerDatabase database, bool asynchronous)
    {
        if (asynchronous)
            return database.SaveChangesAsync(Token);

        database.SaveChanges();
        return Task.CompletedTask;
    }

    private sealed class PrematureAcceptance(LedgerDatabase database) : IAggregateRebuilder<Ledger>
    {
        public async Task<AggregateRebuildResult?> RebuildAsync(
            Guid id,
            CancellationToken cancellationToken = default
        )
        {
            var result = await new LedgerRebuilder(database).RebuildAsync(id, cancellationToken);
            database.ChangeTracker.AcceptAllChanges();
            return result;
        }
    }

    private sealed class AsyncReads : DbCommandInterceptor
    {
        internal bool Observe { get; set; }
        internal Action? CancelRead { get; set; }
        internal int ReadCount { get; private set; }

        public override InterceptionResult<DbDataReader> ReaderExecuting(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result
        ) =>
            Observe
                ? throw new InvalidOperationException(
                    "Async validation must not issue synchronous reads."
                )
                : result;

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            if (Observe)
            {
                ReadCount++;
                Assert.True(cancellationToken.CanBeCanceled);
                CancelRead?.Invoke();
                cancellationToken.ThrowIfCancellationRequested();
            }

            return ValueTask.FromResult(result);
        }
    }
}
