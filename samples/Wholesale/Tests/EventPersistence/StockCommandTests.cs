using Gloaming.Events.History;
using Gloaming.EventSourcing;
using Gloaming.Samples.Wholesale.Inventory.Contracts;
using Gloaming.Samples.Wholesale.Inventory.StockPositions;
using Gloaming.Tenancy;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using static Gloaming.Samples.Wholesale.Tests.EventPersistence.StockPositionProof;

namespace Gloaming.Samples.Wholesale.Tests.EventPersistence;

// Composes: EventSourcing, Events and Tenancy.
// Protects: Inventory stock commands and conflict classification.
public sealed class StockCommandTests(PostgreSqlFixture postgres)
{
    [Fact]
    public async Task StockCommand_InTheCallerTransaction_IsVisibleToOtherScopesOnlyAfterCommit()
    {
        string connection = await DatabaseAsync(postgres);
        await using var provider = Provider(connection);
        await using (var write = Scope(provider, Alpha))
        {
            var database = Context(write);
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            Assert.Equal((1, 0m), Proposed(await CreateAsync(write)));
            await AssertReadAsync(provider, null);
            await database.SaveChangesAsync(Token);
            await AssertReadAsync(provider, null);
            await transaction.CommitAsync(Token);
        }

        await AssertReadAsync(provider, (1, 0m));
        await using (var write = Scope(provider, Alpha))
        {
            var database = Context(write);
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            Assert.Equal((3, 5m), Proposed(await AppendAsync(write, 1, InitialBatch)));
            await AssertReadAsync(provider, (1, 0m));
            await database.SaveChangesAsync(Token);
            await AssertReadAsync(provider, (1, 0m));
            await transaction.CommitAsync(Token);
        }

        await AssertReadAsync(provider, (3, 5m));
        Assert.Equal(3, await EventCountAsync(connection));
    }

    [Fact]
    public async Task StockReceipt_OnANewPositionBeforeItsFirstAppend_IsStoredWithTheOpening()
    {
        string connection = await DatabaseAsync(postgres);
        await using var provider = Provider(connection);
        await using (var write = Scope(provider, Alpha))
        {
            var database = Context(write);
            var store = write
                .ServiceProvider.WithClock(Opened)
                .GetRequiredService<IEventStore<StockPositionAggregate>>();
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            Assert.Null(await store.GetForWritingAsync(Id, 0, Token));
            var position = StockPositionAggregate.Create(
                new OpenStockPosition(Id, Guid.NewGuid(), Guid.NewGuid(), "EA", 0)
            );
            position.Receive([new StockReceipt(5)]);
            await store.AppendAsync(position, Token);
            await database.SaveChangesAsync(Token);
            await transaction.CommitAsync(Token);
        }

        await AssertReadAsync(provider, (2, 5m));
        Assert.Equal(2, await EventCountAsync(connection));
    }

    [Fact]
    public async Task StockCommand_AtAWrongVersionOrOrganization_LeavesTheOwnersHistoryUnchanged()
    {
        string connection = await SeedAsync(postgres);
        await using var provider = Provider(connection);
        await using (var write = Scope(provider, Alpha))
        {
            var database = Context(write);
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            Assert.Equal("conflict", Status(await CreateAsync(write)));
            Assert.Equal("conflict", Status(await AppendAsync(write, 2, InitialBatch)));
            Assert.Equal("conflict", Status(await AppendAsync(write, 4, InitialBatch)));
            Assert.Empty(database.ChangeTracker.Entries());
        }

        await using (var write = Scope(provider, Beta))
        {
            var database = Context(write);
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            Assert.Equal("not-found", Status(await AppendAsync(write, 3, InitialBatch)));
            Assert.Equal((1, 0m), Proposed(await CreateAsync(write)));
            await database.SaveChangesAsync(Token);
            await transaction.CommitAsync(Token);
        }

        await AssertReadAsync(provider, (3, 5m));
        await AssertReadAsync(provider, (1, 0m), Beta);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("tenantless")]
    [InlineData("transaction")]
    [InlineData("empty")]
    [InlineData("quantity")]
    [InlineData("negative-version")]
    [InlineData("creation-version")]
    public async Task StockCommand_WithAnInvalidContextOrInput_IsRejectedWithoutTracking(
        string fault
    )
    {
        string connection = await SeedAsync(postgres);
        await using var provider = Provider(connection);
        await using var write = fault is "missing" or "tenantless"
            ? provider.CreateAsyncScope()
            : Scope(provider, Alpha);
        if (fault == "tenantless")
            write
                .ServiceProvider.GetRequiredService<ITenantContextInitializer>()
                .Initialize(TenantContext.Tenantless());
        var database = Context(write);
        await using var transaction =
            fault == "transaction" ? null : await database.Database.BeginTransactionAsync(Token);
        Task<StockPositionChangeResult> action() =>
            fault == "creation-version"
                ? CreateAsync(write, expected: 1)
                : AppendAsync(
                    write,
                    fault == "negative-version" ? -1 : 3,
                    fault == "empty" ? []
                        : fault == "quantity" ? [0]
                        : InitialBatch
                );
        if (fault == "tenantless")
            await Assert.ThrowsAsync<TenantRequiredException>(action);
        else if (fault is "missing" or "transaction")
            await Assert.ThrowsAsync<InvalidOperationException>(action);
        else
            await Assert.ThrowsAnyAsync<ArgumentException>(action);
        Assert.Empty(database.ChangeTracker.Entries());
        await AssertReadAsync(provider, (3, 5m));
    }

    [Fact]
    public async Task ReceiptBatch_WithAnInvalidSecondQuantity_IsRejectedWithoutTracking()
    {
        string connection = await SeedAsync(postgres);
        await using var provider = Provider(connection);
        await using (var scope = Scope(provider, Alpha))
        {
            var database = Context(scope);
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
                AppendAsync(scope, 3, [7m, -1m])
            );
            Assert.Empty(database.ChangeTracker.Entries());
        }

        await AssertReadAsync(provider, (3, 5m));
        await CommitBatchAsync(provider, 3, WinningBatch);
        await AssertReadAsync(provider, (5, 20m));
    }

    [Fact]
    public async Task ReceiptBatch_OverflowingTheOnHandQuantity_IsRejectedWithoutTracking()
    {
        string connection = await SeedAsync(postgres);
        await using var provider = Provider(connection);
        await using (var scope = Scope(provider, Alpha))
        {
            var database = Context(scope);
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            await Assert.ThrowsAsync<OverflowException>(() =>
                AppendAsync(scope, 3, [7m, decimal.MaxValue])
            );
            Assert.Empty(database.ChangeTracker.Entries());
        }

        await AssertReadAsync(provider, (3, 5m));
        await CommitBatchAsync(provider, 3, WinningBatch);
        await AssertReadAsync(provider, (5, 20m));
    }

    [Fact]
    public async Task EventBatch_ClaimingAStoredStreamVersion_FailsOnSaveAsAConflictAndStoresNoEvent()
    {
        string connection = await SeedAsync(postgres);
        // Every new event claims a stored position.
        await Sql.ExecuteAsync(
            connection,
            $"CREATE FUNCTION {Schema}.test_fault() RETURNS trigger LANGUAGE plpgsql AS 'BEGIN NEW.stream_version := 3; RETURN NEW; END'; CREATE TRIGGER test_fault BEFORE INSERT ON {Schema}.events FOR EACH ROW EXECUTE FUNCTION {Schema}.test_fault()",
            Token
        );
        await using var provider = Provider(connection);
        await using (var write = Scope(provider, Alpha))
        {
            var database = Context(write);
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            Proposed(await AppendAsync(write, 3, WinningBatch));
            var failure = await Assert.ThrowsAnyAsync<DbUpdateException>(() =>
                database.SaveChangesAsync(Token)
            );
            Assert.True(IsConflict(failure));
            Assert.Equal(
                PostgresErrorCodes.UniqueViolation,
                Assert.IsType<PostgresException>(failure.InnerException).SqlState
            );
            await transaction.RollbackAsync(CancellationToken.None);
        }

        await AssertReadAsync(provider, (3, 5m));
        Assert.Equal(3, await EventCountAsync(connection));
        await Sql.ExecuteAsync(
            connection,
            $"DROP TRIGGER test_fault ON {Schema}.events; DROP FUNCTION {Schema}.test_fault()",
            Token
        );
        await using var fresh = Scope(provider, Alpha);
        var freshDatabase = Context(fresh);
        await using var freshTransaction = await freshDatabase.Database.BeginTransactionAsync(
            Token
        );
        Proposed(await AppendAsync(fresh, 3, WinningBatch));
        await freshDatabase.SaveChangesAsync(Token);
        await freshTransaction.CommitAsync(Token);
        await AssertReadAsync(provider, (5, 20m));
    }

    [Fact]
    public async Task StockHistory_WithAMissingEvent_FailsOnlyTheHistoryRead()
    {
        string connection = await SeedAsync(postgres);
        await Sql.ExecuteAsync(
            connection,
            $"DELETE FROM {Schema}.events WHERE stream_version = 2",
            Token
        );
        await using var provider = Provider(connection);
        await using (var write = Scope(provider, Alpha))
        {
            var database = Context(write);
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            Proposed(await AppendAsync(write, 3, WinningBatch));
            await database.SaveChangesAsync(Token);
            await transaction.CommitAsync(Token);
        }

        await using var read = Scope(provider, Alpha);
        Assert.Equal((5, 20m), await CurrentAsync(read));
        await Assert.ThrowsAsync<EventHistoryException>(async () =>
        {
            await read
                .ServiceProvider.GetRequiredService<StockPositionHistoryReader>()
                .ReadCurrentAsync(Id, Token);
        });
        Assert.Equal(4, await EventCountAsync(connection));
    }

    [Fact]
    public async Task StockReceipt_ByARoleThatCannotReadEvents_CommitsWhileHistoryReadIsDenied()
    {
        string connection = await SeedAsync(postgres);
        string schema = Schema;
        string role = "inline_writer_" + Guid.NewGuid().ToString("N");
        await Sql.ExecuteAsync(
            connection,
            $"""
            CREATE ROLE {role} LOGIN PASSWORD 'test-only-inline';
            GRANT USAGE ON SCHEMA {schema} TO {role};
            GRANT SELECT, INSERT, UPDATE ON ALL TABLES IN SCHEMA {schema} TO {role};
            REVOKE SELECT ON {schema}.events FROM {role};
            """,
            Token
        );
        var restricted = new NpgsqlConnectionStringBuilder(connection)
        {
            Username = role,
            Password = "test-only-inline",
        };
        await using var provider = Provider(restricted.ConnectionString);
        await using (var read = Scope(provider, Alpha))
        {
            Assert.Equal((3, 5m), await CurrentAsync(read));
            var failure = await Assert.ThrowsAsync<PostgresException>(async () =>
            {
                await read
                    .ServiceProvider.GetRequiredService<StockPositionHistoryReader>()
                    .ReadCurrentAsync(Id, Token);
            });
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, failure.SqlState);
        }

        await using (var write = Scope(provider, Alpha))
        {
            var database = Context(write);
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            Assert.Equal((5, 20m), Proposed(await AppendAsync(write, 3, WinningBatch)));
            await database.SaveChangesAsync(Token);
            await transaction.CommitAsync(Token);
        }

        await using var administrator = Provider(connection);
        await AssertReadAsync(administrator, (5, 20m));
    }
}
