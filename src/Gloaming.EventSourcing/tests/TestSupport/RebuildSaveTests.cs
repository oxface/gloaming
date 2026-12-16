using Gloaming.EntityFrameworkCore;
using Gloaming.EventSourcing.EntityFrameworkCore;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static Gloaming.EventSourcing.TestSupport.RebuildConsumer;

namespace Gloaming.EventSourcing.TestSupport;

// The rebuild saves its own repair inside the caller's transaction, so nothing can run between
// staging and saving; the save guard accepts the state replacement only during that save.
public abstract class RebuildSaveTests(TestDatabase provider)
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task RebuildSavesItsRepairInTheCallersTransaction(bool missing, bool commit)
    {
        var (connection, id) = await DamagedAsync(missing);
        await using var guarded = Guarded.Open(provider, connection);
        var database = guarded.Database;
        await using var transaction = await database.Database.BeginTransactionAsync(Token);

        Assert.Equal(2, (await new LedgerRebuilder(database).RebuildAsync(id, Token))!.Version);

        // The repair is written and no longer tracked; the caller only ends the transaction.
        Assert.Empty(database.ChangeTracker.Entries());
        if (commit)
        {
            await transaction.CommitAsync(Token);
            await AssertCommittedAsync(provider, connection, id);
        }
        else
        {
            await transaction.RollbackAsync(Token);
            await AssertUnrepairedAsync(connection, missing);
        }
    }

    [Fact]
    public async Task RebuildingRequiresTheCallersTransaction()
    {
        var (connection, id) = await DamagedAsync(false);
        var commands = new CommandTrace();
        await using var database = Open(provider, connection, commands);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new LedgerRebuilder(database).RebuildAsync(id, Token)
        );

        Assert.Equal("Rebuild inside the caller's transaction.", error.Message);
        Assert.Empty(commands.Commands);
        await AssertUnrepairedAsync(connection, missing: false);
    }

    [Fact]
    public async Task RebuildingRequiresAContextThatTracksNoEntities()
    {
        var (connection, id) = await DamagedAsync(false);
        var commands = new CommandTrace();
        await using var database = Open(provider, connection, commands);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        // The rebuild saves everything the context tracks, so it refuses to start beside
        // other tracked entities.
        await database.Set<StoredEventRecord>().FirstAsync(Token);
        int observed = commands.Commands.Count;

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new LedgerRebuilder(database).RebuildAsync(id, Token)
        );

        Assert.Equal("Rebuild in a context that tracks no entities.", error.Message);
        Assert.Equal(observed, commands.Commands.Count);
        database.ChangeTracker.Clear();
        await new LedgerRebuilder(database).RebuildAsync(id, Token);
        await transaction.CommitAsync(Token);
        await AssertCommittedAsync(provider, connection, id);
    }

    [Fact]
    public async Task SuccessiveRebuildsInOneTransactionEachSave()
    {
        var (connection, id) = await DamagedAsync(false);
        await using var database = Open(provider, connection);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);

        await new LedgerRebuilder(database).RebuildAsync(id, Token);
        await new LedgerRebuilder(database).RebuildAsync(id, Token);

        await transaction.CommitAsync(Token);
        await AssertCommittedAsync(provider, connection, id);
    }

    // The save coordinator validates after SavingChanges handlers have run.
    [Fact]
    public async Task ARebuildSaveWritesOnlyItsHeaderAndState()
    {
        var (connection, id) = await DamagedAsync(false);
        await using var guarded = Guarded.Open(provider, connection);
        var database = guarded.Database;
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        database.SavingChanges += (_, _) => _ = database.Set<StoredEventRecord>().First();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new LedgerRebuilder(database).RebuildAsync(id, Token)
        );

        Assert.Equal(
            "A rebuild save writes only its stream header and inline state.",
            error.Message
        );
        await transaction.RollbackAsync(Token);
        await AssertUnrepairedAsync(connection, missing: false);
    }

    private sealed class Guarded : IAsyncDisposable
    {
        private readonly ServiceProvider? container;
        private readonly AsyncServiceScope? scope;

        private Guarded(
            LedgerDatabase database,
            ServiceProvider? container,
            AsyncServiceScope? scope
        )
        {
            Database = database;
            this.container = container;
            this.scope = scope;
        }

        internal LedgerDatabase Database { get; }

        internal static Guarded Open(TestDatabase provider, string connection)
        {
            var services = new ServiceCollection();
            services.AddEventStreamValidation<LedgerDatabase>();
            services.AddDbContext<LedgerDatabase>(
                (dependencies, options) =>
                    options
                        .UseLedger(provider, connection)
                        .ConfigureGloamingCapabilities<LedgerDatabase>(dependencies)
            );
            var container = services.BuildServiceProvider();
            var scope = container.CreateAsyncScope();
            return new(
                scope.ServiceProvider.GetRequiredService<LedgerDatabase>(),
                container,
                scope
            );
        }

        public async ValueTask DisposeAsync()
        {
            if (scope is not { } created)
            {
                await Database.DisposeAsync();
                return;
            }

            await created.DisposeAsync();
            await container!.DisposeAsync();
        }
    }

    private async Task<(string Connection, Guid Id)> DamagedAsync(bool missing)
    {
        var seeded = await SeedAsync(provider);
        await ExecuteAsync(
            provider,
            seeded.Connection,
            missing ? DeleteStateSql(provider) : SetStateSql(provider, "[]")
        );
        return seeded;
    }

    private async Task AssertUnrepairedAsync(string connection, bool missing)
    {
        await using var verify = Open(provider, connection);
        var row = await verify.Set<BalanceRow>().SingleOrDefaultAsync(Token);
        if (missing)
            Assert.Null(row);
        else
            Assert.Equal("[]", Assert.IsType<BalanceRow>(row).State.GetRawText());
    }
}
