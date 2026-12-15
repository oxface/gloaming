using Gloaming.EntityFrameworkCore;
using Gloaming.EventSourcing.EntityFrameworkCore;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static Gloaming.EventSourcing.Postgres.IntegrationTests.RebuildConsumer;

namespace Gloaming.EventSourcing.Postgres.IntegrationTests;

// The rebuild saves its own repair inside the caller's transaction, so nothing can run between
// staging and saving; the save guard accepts the state replacement only during that save.
public sealed class RebuildSaveTests(PostgreSqlFixture postgres) : IClassFixture<PostgreSqlFixture>
{
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public async Task RebuildSavesItsRepairInTheCallersTransaction(
        bool missing,
        bool registered,
        bool commit
    )
    {
        var (connection, id) = await DamagedAsync(missing);
        await using var guarded = Guarded.Open(connection, registered);
        var database = guarded.Database;
        await using var transaction = await database.Database.BeginTransactionAsync(Token);

        Assert.Equal(2, (await new LedgerRebuilder(database).RebuildAsync(id, Token))!.Version);

        // The repair is written and no longer tracked; the caller only ends the transaction.
        Assert.Empty(database.ChangeTracker.Entries());
        if (commit)
        {
            await transaction.CommitAsync(Token);
            await AssertCommittedAsync(connection, id);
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
        await using var database = Open(connection, commands);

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
        await using var database = Open(connection, commands);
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
        await AssertCommittedAsync(connection, id);
    }

    [Fact]
    public async Task SuccessiveRebuildsInOneTransactionEachSave()
    {
        var (connection, id) = await DamagedAsync(false);
        await using var database = Open(connection);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);

        await new LedgerRebuilder(database).RebuildAsync(id, Token);
        await new LedgerRebuilder(database).RebuildAsync(id, Token);

        await transaction.CommitAsync(Token);
        await AssertCommittedAsync(connection, id);
    }

    // Only the registered capability validates after SavingChanges handlers have run; an explicit
    // guard in a save override validates before them.
    [Fact]
    public async Task ARebuildSaveWritesOnlyItsHeaderAndState()
    {
        var (connection, id) = await DamagedAsync(false);
        await using var guarded = Guarded.Open(connection, registered: true);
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

        internal static Guarded Open(string connection, bool registered)
        {
            if (!registered)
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
}
