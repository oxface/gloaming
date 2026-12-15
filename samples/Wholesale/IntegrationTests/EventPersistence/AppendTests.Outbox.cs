using Gloaming.Messaging;
using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Persistence.EntityFrameworkCore;
using Gloaming.Samples.Wholesale.IntegrationTests.Scenarios.EventPersistence;
using Gloaming.Samples.Wholesale.Inventory;
using Gloaming.Samples.Wholesale.Inventory.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Samples.Wholesale.IntegrationTests.EventPersistence;

// Composes: EventSourcing, the Messaging outbox and Tenancy.
// Protects: which stock issues send a reply.
public sealed partial class AppendTests
{
    [Fact]
    public async Task DirectIssueCommitsTheWholeBatchWithoutAWorkflowReplyAndRejectionCommitsNothing()
    {
        string connection = await SeedAsync();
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
    public async Task FailureInAnyParticipantRollsBackEventsAndStateThenFreshIssueRecovers(
        string fault
    )
    {
        string connection = await SeedAsync();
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
        await ExecuteAsync(
            connection,
            $"ALTER TABLE inventory.{table} DROP CONSTRAINT {constraint}"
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
    public async Task RollbackAndCompetingDirectIssuesStageNoReplyAndRebuildHasNoExternalEffects()
    {
        string connection = await SeedAsync();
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

    [Fact]
    public async Task OutboxUsesTheExistingTrustedOwnershipSavePolicy()
    {
        string connection = await DatabaseAsync();
        await using var provider = Provider(connection);
        await using var scope = Scope(provider, Alpha);
        var database = scope.ServiceProvider.GetRequiredService<InventoryDbContext>();
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        scope
            .ServiceProvider.GetRequiredService<IOutbox<InventoryDbContext>>()
            .Enqueue(
                new OutgoingMessage(
                    Guid.NewGuid(),
                    "d",
                    "m",
                    1,
                    System.Text.Json.JsonSerializer.SerializeToElement(new { amount = 1 }),
                    Beta
                )
            );
        await Assert.ThrowsAsync<TenantOwnershipException>(() => database.SaveChangesAsync(Token));
        await transaction.RollbackAsync(Token);
        await AssertOutboxAsync(provider, 0);
    }

    private static async Task AssertOutboxAsync(ServiceProvider provider, int expected)
    {
        await using var scope = Scope(provider, Alpha);
        Assert.Equal(expected, await Context(scope).Set<OutboxMessageRecord>().CountAsync(Token));
    }
}
