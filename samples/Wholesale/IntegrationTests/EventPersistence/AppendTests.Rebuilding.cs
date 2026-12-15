using Gloaming.Events.Serialization;
using Gloaming.Samples.Wholesale.IntegrationTests.Scenarios.EventPersistence;
using Gloaming.Samples.Wholesale.Inventory;
using Gloaming.Samples.Wholesale.Inventory.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Gloaming.Samples.Wholesale.IntegrationTests.EventPersistence;

// Composes: EventSourcing rebuild, Events serialization and Tenancy.
// Protects: the Inventory rebuild command.
public sealed partial class AppendTests
{
    [Fact]
    public async Task RepairRollbackAndForeignTenantLeaveHistoryAndServingStateAlone()
    {
        string connection = await SeedAsync();
        await using var provider = RebuildProvider(connection);
        await using (var foreign = Scope(provider, Beta))
        {
            var database = Context(foreign);
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            Assert.True(await RebuildAsync(foreign) is StockPositionRebuildResult.NotFound);
            Assert.Empty(database.ChangeTracker.Entries());
        }

        await using (var repair = Scope(provider, Alpha))
        {
            var database = Context(repair);
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            Rebuilt(await RebuildAsync(repair));
            await transaction.RollbackAsync(Token);
        }

        await AssertReadAsync(provider, (3, 5m));
        await using var fresh = Scope(provider, Alpha);
        var freshDatabase = Context(fresh);
        await using var freshTransaction = await freshDatabase.Database.BeginTransactionAsync(
            Token
        );
        Rebuilt(await RebuildAsync(fresh));
        await freshTransaction.CommitAsync(Token);
        Assert.Equal(3, await EventCountAsync(connection));
    }

    [Fact]
    public async Task MaintenanceJourneyUsesInventoryContracts()
    {
        string connection = await DatabaseAsync();
        using var output = new StringWriter();
        await RebuildJourney.RunAsync(connection, output, Token);
        Assert.Contains("inventory rebuilt", output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnotherAdmittedOwnerCanWriteSameIdDuringUncommittedRepair()
    {
        string connection = await SeedAsync();
        await using var provider = RebuildProvider(connection);
        await using var repair = Scope(provider, Alpha);
        var database = Context(repair);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        Rebuilt(await RebuildAsync(repair));
        await using var other = Scope(provider, Beta);
        var otherDatabase = Context(other);
        await using var otherTransaction = await otherDatabase.Database.BeginTransactionAsync(
            Token
        );
        Assert.Equal(
            (1, 0m),
            Proposed(await CreateAsync(other).WaitAsync(TimeSpan.FromSeconds(5), Token))
        );
        await otherDatabase.SaveChangesAsync(Token);
        await otherTransaction.CommitAsync(Token);
        await database.SaveChangesAsync(Token);
        await transaction.CommitAsync(Token);
        await AssertReadAsync(provider, (1, 0m), Beta);
        await AssertReadAsync(provider, (3, 5m));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReplayRetainsConsumerSchemaAndDomainSequenceFailuresBeforeTracking(
        bool invalidSequence
    )
    {
        string connection = await SeedAsync();
        string table = $"{Schema}.events";
        await ExecuteAsync(
            connection,
            invalidSequence
                ? $"UPDATE {table} AS target SET event_name = source.event_name, schema_version = source.schema_version, payload = source.payload FROM {table} AS source WHERE target.stream_version = 1 AND source.stream_version = 2"
                : $"UPDATE {table} SET schema_version = 999 WHERE stream_version = 1"
        );
        await using var provider = RebuildProvider(connection);
        await using var repair = Scope(provider, Alpha);
        var database = Context(repair);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        if (invalidSequence)
            await Assert.ThrowsAsync<InvalidOperationException>(() => RebuildAsync(repair));
        else
            await Assert.ThrowsAsync<EventDecodingException>(() => RebuildAsync(repair));
        Assert.Empty(database.ChangeTracker.Entries());
        await transaction.RollbackAsync(Token);
        await using var read = Scope(provider, Alpha);
        Assert.Equal((3, 5m), await CurrentAsync(read));
        Assert.Equal(3, await EventCountAsync(connection));
    }

    private static ServiceProvider RebuildProvider(string connection)
    {
        var services = DemoComposition.CreateServices(connection);
        services.AddStockPositionRebuilding();
        services.AddScoped<TestClock>();
        services.AddScoped<TimeProvider>(provider => provider.GetRequiredService<TestClock>());
        return services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
        );
    }

    private static async Task<StockPositionRebuildResult> RebuildAsync(AsyncServiceScope scope) =>
        await scope
            .ServiceProvider.GetRequiredService<IStockPositionRebuilding>()
            .RebuildAsync(Id, Token);

    private static (long Version, DateTimeOffset RecordedAt) Rebuilt(
        StockPositionRebuildResult result
    ) =>
        result switch
        {
            StockPositionRebuildResult.Changed saved => (saved.Version, saved.RecordedAt),
            _ => throw new InvalidOperationException("Expected a saved rebuild."),
        };

    // Waits until some backend of this test's database waits on a row lock.
    private static async Task LockWaitAsync(string connection)
    {
        await using var observer = new NpgsqlConnection(connection);
        await observer.OpenAsync(Token);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        while (true)
        {
            await using var command = new NpgsqlCommand(
                "SELECT EXISTS (SELECT FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock')",
                observer
            );
            if ((bool)(await command.ExecuteScalarAsync(timeout.Token))!)
                return;
            await Task.Delay(20, timeout.Token);
        }
    }
}
