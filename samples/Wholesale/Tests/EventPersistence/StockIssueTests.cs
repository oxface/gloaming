using Gloaming.Samples.Wholesale.Inventory.Contracts;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static Gloaming.Samples.Wholesale.Tests.EventPersistence.StockPositionProof;

namespace Gloaming.Samples.Wholesale.Tests.EventPersistence;

// Composes: EventSourcing, the Messaging outbox and Tenancy.
// Protects: stock-issue eligibility; a direct stock issue commits as one batch and sends no reply.
public sealed class StockIssueTests(PostgreSqlFixture postgres)
{
    [Fact]
    public async Task StockIssue_OfMoreThanIsAvailableInTotal_IsDeclinedAsAWholeBatch()
    {
        string connection = await SeedAsync(postgres); // Version 3, on-hand 5.
        await using var provider = Provider(connection);
        await using (var rejected = Scope(provider, Alpha))
        {
            var database = Context(rejected);
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            Assert.Equal(
                new StockPositionChangeResult.InsufficientStock(5, 6),
                await IssueAsync(rejected, 3, [3, 3])
            );
            Assert.Empty(database.ChangeTracker.Entries());
            await database.SaveChangesAsync(Token);
            await transaction.CommitAsync(Token);
        }

        await AssertReadAsync(provider, (3, 5));
        await using (var write = Scope(provider, Alpha))
        {
            var database = Context(write);
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            Assert.Equal((5, 1m), Proposed(await IssueAsync(write, 3, [2, 2])));
            await AssertReadAsync(provider, (3, 5));
            await database.SaveChangesAsync(Token);
            await AssertReadAsync(provider, (3, 5));
            await transaction.CommitAsync(Token);
        }

        await AssertReadAsync(provider, (5, 1));
        await using (var fresh = Scope(provider, Alpha))
        {
            var database = Context(fresh);
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            Assert.Equal(
                new StockPositionChangeResult.InsufficientStock(1, 2),
                await IssueAsync(fresh, 5, [1, 1])
            );
            Assert.Empty(database.ChangeTracker.Entries());
            Assert.Equal((6, 0m), Proposed(await IssueAsync(fresh, 5, [1])));
            await database.SaveChangesAsync(Token);
            await transaction.CommitAsync(Token);
        }

        await AssertReadAsync(provider, (6, 0)); // Includes deterministic live replay.
        Assert.Equal(6, await EventCountAsync(connection));
    }

    [Fact]
    public async Task CompetingStockIssues_AtOneVersion_ConflictOnTheSecondSave()
    {
        string connection = await SeedAsync(postgres);
        await using var provider = Provider(connection);
        await using (var winner = Scope(provider, Alpha))
        await using (var loser = Scope(provider, Alpha))
        {
            var winnerDatabase = Context(winner);
            var loserDatabase = Context(loser);
            await using var winningTransaction =
                await winnerDatabase.Database.BeginTransactionAsync(Token);
            await using var losingTransaction = await loserDatabase.Database.BeginTransactionAsync(
                Token
            );
            Assert.Equal((5, 1m), Proposed(await IssueAsync(winner, 3, [3, 1])));
            Assert.Equal((5, 1m), Proposed(await IssueAsync(loser, 3, [2, 2])));
            await winnerDatabase.SaveChangesAsync(Token);
            await winningTransaction.CommitAsync(Token);
            var failure = await Assert.ThrowsAnyAsync<DbUpdateException>(() =>
                loserDatabase.SaveChangesAsync(Token)
            );
            Assert.True(IsConflict(failure));
            await losingTransaction.RollbackAsync(CancellationToken.None);
        }

        await AssertReadAsync(provider, (5, 1));
        Assert.Equal(5, await EventCountAsync(connection));
        await using (var fresh = Scope(provider, Alpha))
        {
            var database = Context(fresh);
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            Assert.Equal(
                new StockPositionChangeResult.InsufficientStock(1, 4),
                await IssueAsync(fresh, 5, [2, 2])
            );
            Assert.Empty(database.ChangeTracker.Entries());
            Assert.Equal((6, 0m), Proposed(await IssueAsync(fresh, 5, [1])));
            await database.SaveChangesAsync(Token);
            await transaction.CommitAsync(Token);
        }

        await AssertReadAsync(provider, (6, 0));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("behind")]
    [InlineData("timestamp")]
    public async Task StockIssue_WithAMissingOrMismatchedStateRow_IsRejectedAsCorrupt(string damage)
    {
        string connection = await SeedAsync(postgres);
        await Sql.ExecuteAsync(
            connection,
            damage switch
            {
                "missing" => "DELETE FROM inventory.stock_position_current",
                "behind" => "UPDATE inventory.stock_position_current SET version = 2",
                _ =>
                    "UPDATE inventory.stock_position_current SET recorded_at = recorded_at - interval '1 second'",
            },
            Token
        );
        await using var provider = Provider(connection);
        await using var write = Scope(provider, Alpha);
        var database = Context(write);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        await Assert.ThrowsAsync<InvalidDataException>(() => IssueAsync(write, 3, [1]));
        Assert.Empty(database.ChangeTracker.Entries());
        Assert.Equal(3, await EventCountAsync(connection));
    }

    [Fact]
    public async Task StockIssue_WithAnIssueCommittedJustBeforeItsStateRead_ReturnsAConflict()
    {
        string connection = await SeedAsync(postgres);
        await using var winner = Provider(connection);
        var observation = new QueryObservation("inventory")
        {
            BeforeInlineRead = async cancellation =>
            {
                await using var operation = Scope(winner, Alpha);
                var database = Context(operation);
                await using var transaction = await database.Database.BeginTransactionAsync(
                    cancellation
                );
                Proposed(await IssueAsync(operation, 3, [4]));
                await database.SaveChangesAsync(cancellation);
                await transaction.CommitAsync(cancellation);
            },
        };
        await using var provider = Provider(connection, observation);
        await using var loser = Scope(provider, Alpha);
        var loserDatabase = Context(loser);
        await using var loserTransaction = await loserDatabase.Database.BeginTransactionAsync(
            Token
        );
        Assert.IsType<StockPositionChangeResult.Conflict>(await IssueAsync(loser, 3, [2]));
        Assert.Empty(loserDatabase.ChangeTracker.Entries());
        await AssertReadAsync(winner, (4, 1));
    }

    [Fact]
    public async Task StockIssue_FromAnotherOrganizationOrAtAStaleVersion_LeavesStockUnchanged()
    {
        string connection = await SeedAsync(postgres);
        await using var provider = Provider(connection);
        await using (var foreign = Scope(provider, Beta))
        {
            var database = Context(foreign);
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            Assert.IsType<StockPositionChangeResult.NotFound>(await IssueAsync(foreign, 3, [1]));
            Assert.Empty(database.ChangeTracker.Entries());
            Proposed(await CreateAsync(foreign));
            await database.SaveChangesAsync(Token);
            await transaction.CommitAsync(Token);
        }

        await using (var foreign = Scope(provider, Beta))
        {
            var database = Context(foreign);
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            Proposed(await AppendAsync(foreign, 1, [9]));
            await database.SaveChangesAsync(Token);
            await transaction.CommitAsync(Token);
        }

        await using (var foreign = Scope(provider, Beta))
        {
            var database = Context(foreign);
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            Assert.Equal((3, 1m), Proposed(await IssueAsync(foreign, 2, [8])));
            await database.SaveChangesAsync(Token);
            await transaction.CommitAsync(Token);
        }

        await using (var stale = Scope(provider, Alpha))
        {
            var database = Context(stale);
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            Assert.IsType<StockPositionChangeResult.Conflict>(await IssueAsync(stale, 2, [1]));
            Assert.Empty(database.ChangeTracker.Entries());
        }

        await AssertReadAsync(provider, (3, 5));
        await AssertReadAsync(provider, (3, 1), Beta);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IssueBatch_WithAZeroOrOverflowingQuantity_IsRejectedWithoutTracking(
        bool overflow
    )
    {
        string connection = await SeedAsync(postgres);
        await using var provider = Provider(connection);
        await using var operation = Scope(provider, Alpha);
        var database = Context(operation);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        if (overflow)
            await Assert.ThrowsAsync<OverflowException>(() =>
                IssueAsync(operation, 3, [decimal.MaxValue, 1])
            );
        else
            await Assert.ThrowsAnyAsync<ArgumentException>(() => IssueAsync(operation, 3, [1, 0]));
        Assert.Empty(database.ChangeTracker.Entries());
        await AssertReadAsync(provider, (3, 5));
    }

    [Fact]
    public async Task DirectStockIssue_WithinOrBeyondStock_CommitsAllOrNothingAndQueuesNoReply()
    {
        string connection = await SeedAsync(postgres);
        await using var provider = Provider(connection);
        await using (var rejected = Scope(provider, Alpha))
        {
            var database = Context(rejected);
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            Assert.IsType<StockPositionChangeResult.InsufficientStock>(
                await IssueAsync(rejected, 3, [3, 3])
            );
            await database.SaveChangesAsync(Token);
            await transaction.CommitAsync(Token);
        }

        await AssertReadAsync(provider, (3, 5m));
        await using (var writer = Scope(provider, Alpha))
        {
            var database = Context(writer);
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            Assert.Equal((5, 2m), Proposed(await IssueAsync(writer, 3, [2, 1])));
            await database.SaveChangesAsync(Token);
            await transaction.CommitAsync(Token);
        }

        // A direct or operator issue is not a workflow request; only admitted commands reply.
        await AssertReadAsync(provider, (5, 2m));
        Assert.Equal(5, await EventCountAsync(connection));
        await AssertOutboxAsync(provider, 0);
    }

    [Theory]
    [InlineData("current")]
    [InlineData("header")]
    [InlineData("later-event")]
    public async Task StockIssue_WhenASaveWriteFails_ChangesNeitherHistoryNorStateAndCanBeRetried(
        string fault
    )
    {
        string connection = await SeedAsync(postgres);
        await FaultAsync(connection, fault);
        await using var provider = Provider(connection);
        await using (var writer = Scope(provider, Alpha))
        {
            var database = Context(writer);
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            Proposed(await IssueAsync(writer, 3, [2, 1]));
            await Assert.ThrowsAsync<DbUpdateException>(() => database.SaveChangesAsync(Token));
            await transaction.RollbackAsync(Token);
        }

        await AssertReadAsync(provider, (3, 5m));
        Assert.Equal(3, await EventCountAsync(connection));
        await AssertOutboxAsync(provider, 0);
        string table = fault switch
        {
            "current" => CurrentTable,
            "header" => "event_streams",
            _ => "events",
        };
        string constraint = fault switch
        {
            "current" => "test_view_fault",
            "header" => "test_header_fault",
            _ => "test_event_fault",
        };
        await Sql.ExecuteAsync(
            connection,
            $"ALTER TABLE inventory.{table} DROP CONSTRAINT {constraint}",
            Token
        );
        await using var fresh = Scope(provider, Alpha);
        var recovered = Context(fresh);
        await using var recovery = await recovered.Database.BeginTransactionAsync(Token);
        Proposed(await IssueAsync(fresh, 3, [2, 1]));
        await recovered.SaveChangesAsync(Token);
        await recovery.CommitAsync(Token);
        await AssertReadAsync(provider, (5, 2m));
        await AssertOutboxAsync(provider, 0);
    }

    [Fact]
    public async Task StockIssueAndRebuild_OutsideAWorkflow_PutNothingInTheOutbox()
    {
        string connection = await SeedAsync(postgres);
        await using var provider = RebuildProvider(connection);
        await using (var rolledBack = Scope(provider, Alpha))
        {
            var database = Context(rolledBack);
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            Proposed(await IssueAsync(rolledBack, 3, [1]));
            await database.SaveChangesAsync(Token);
            await transaction.RollbackAsync(Token);
        }

        await AssertOutboxAsync(provider, 0);
        await using (var winner = Scope(provider, Alpha))
        await using (var loser = Scope(provider, Alpha))
        {
            var first = Context(winner);
            var second = Context(loser);
            await using var winningTransaction = await first.Database.BeginTransactionAsync(Token);
            await using var losingTransaction = await second.Database.BeginTransactionAsync(Token);
            Proposed(await IssueAsync(winner, 3, [4]));
            Proposed(await IssueAsync(loser, 3, [3]));
            await first.SaveChangesAsync(Token);
            await winningTransaction.CommitAsync(Token);
            var conflict = await Assert.ThrowsAnyAsync<DbUpdateException>(() =>
                second.SaveChangesAsync(Token)
            );
            Assert.True(IsConflict(conflict));
            await losingTransaction.RollbackAsync(Token);
        }

        await AssertReadAsync(provider, (4, 1m));
        await AssertOutboxAsync(provider, 0);
        await using (var repair = Scope(provider, Alpha))
        {
            var database = Context(repair);
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            Rebuilt(await RebuildAsync(repair));
            await transaction.CommitAsync(Token);
        }

        await AssertOutboxAsync(provider, 0);
    }

    private static Task<StockPositionChangeResult> IssueAsync(
        AsyncServiceScope operation,
        long expected,
        decimal[] quantities
    ) =>
        operation
            .ServiceProvider.WithClock(Changed)
            .GetRequiredService<IStockPositionCommands>()
            .IssueAsync(
                new IssueStock(
                    Id,
                    expected,
                    quantities.Select(quantity => new StockIssue(quantity)).ToArray()
                ),
                Token
            );

    private static Task FaultAsync(string connection, string fault)
    {
        string schema = Schema;
        string statement = fault switch
        {
            "current" =>
                $"ALTER TABLE {schema}.{CurrentTable} ADD CONSTRAINT test_view_fault CHECK (version <= 3)",
            "header" =>
                $"ALTER TABLE {schema}.event_streams ADD CONSTRAINT test_header_fault CHECK (version <= 3)",
            "later-event" =>
                $"ALTER TABLE {schema}.events ADD CONSTRAINT test_event_fault CHECK (stream_version <> 5)",
            _ => throw new ArgumentOutOfRangeException(nameof(fault)),
        };
        return Sql.ExecuteAsync(connection, statement, Token);
    }

    private static async Task AssertOutboxAsync(ServiceProvider provider, int expected)
    {
        await using var scope = Scope(provider, Alpha);
        Assert.Equal(expected, await Context(scope).OutboxRows(Alpha).CountAsync(Token));
    }
}
