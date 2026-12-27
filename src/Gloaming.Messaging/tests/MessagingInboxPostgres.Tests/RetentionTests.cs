using Gloaming.Messaging.Postgres;
using Gloaming.Messaging.TestSupport;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using static Gloaming.Messaging.InboxPostgres.Tests.InboxProof;
using IsolationLevel = System.Data.IsolationLevel;

namespace Gloaming.Messaging.InboxPostgres.Tests;

// Which receipts a retention batch deletes, and what deleting one ends.
public sealed class RetentionTests(PostgreSqlFixture postgres)
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Deduplication_OfAProcessedReceipt_LastsUntilDeletionThenTheDeliveryRunsAgain(
        bool changedEnvelope
    )
    {
        string connection = await DatabaseAsync(postgres);
        Guid counter = Guid.NewGuid();
        await using (var setup = Context(connection))
        {
            setup.Add(
                new SharedState
                {
                    Id = counter,
                    Value = 0,
                    Version = 1,
                }
            );
            await setup.SaveChangesAsync(Token);
        }

        await using var provider = Provider(
            connection,
            new HandlerScenario
            {
                OnHandle = async (database, _, token) =>
                {
                    var state = await database
                        .Set<SharedState>()
                        .SingleAsync(row => row.Id == counter, token);
                    state.Value++;
                },
            }
        );
        var original = Message();
        var changed = Message(original.MessageId, "{\"value\":2}");
        Assert.Equal(InboxReceiveResult.Queued, await ReceiveAsync(provider, original));
        Assert.Equal(InboxProcessingResult.Processed, await ProcessAsync(provider));
        await using var read = Context(connection);
        var retained = await read.Set<InboxRow>().AsNoTracking().SingleAsync(Token);
        Assert.Equal(InboxReceiveResult.AlreadyReceived, await ReceiveAsync(provider, original));
        await Assert.ThrowsAsync<InboxMessageConflictException>(() =>
            ReceiveAsync(provider, changed)
        );
        await SqlAsync(connection, "UPDATE receiver.inbox SET processed_at = '2020-01-01Z'");
        Assert.Equal(InboxReceiveResult.AlreadyReceived, await ReceiveAsync(provider, original));
        await Assert.ThrowsAsync<InboxMessageConflictException>(() =>
            ReceiveAsync(provider, changed)
        );
        Assert.Equal(
            0,
            await read.DeleteProcessedAsync("render", "exports", Cutoff.AddDays(-2), 1, Token)
        );
        Assert.Equal(1, await read.DeleteProcessedAsync("render", "exports", Cutoff, 1, Token));
        Assert.Equal(0, await read.DeleteProcessedAsync("render", "exports", Cutoff, 1, Token));
        Assert.Equal(
            InboxReceiveResult.Queued,
            await ReceiveAsync(provider, changedEnvelope ? changed : original)
        );
        var recreated = await read.Set<InboxRow>().AsNoTracking().SingleAsync(Token);
        Assert.NotEqual(retained.ReceiptId, recreated.ReceiptId);
        Assert.True(recreated.ReceivedAt >= retained.ReceivedAt);
        Assert.Equal(0, recreated.Revision);
        Assert.Equal(0, recreated.FailureCount);
        Assert.Equal(0, recreated.RedriveCount);
        Assert.Equal(InboxProcessingResult.Processed, await ProcessAsync(provider));
        Assert.Equal(InboxProcessingResult.NoWork, await ProcessAsync(provider));
        Assert.Equal(2, (await read.Set<SharedState>().AsNoTracking().SingleAsync(Token)).Value);
    }

    [Fact]
    public async Task InboxRetentionBatch_WithEqualProcessedTimes_DeletesInUuidOrderUpToTheBatchSize()
    {
        string connection = await DatabaseAsync(postgres);
        await using var provider = Provider(connection);
        Guid[] ids =
        [
            Guid.Parse("00000000-0000-0000-0000-000000000001"),
            Guid.Parse("00000000-0000-0000-0000-000000000002"),
            Guid.Parse("ffffffff-0000-0000-0000-000000000001"),
        ];
        foreach (Guid id in ids.Reverse())
            await ReceiveAsync(provider, Message(id));

        await SqlAsync(connection, "UPDATE receiver.inbox SET processed_at = '2020-01-01Z'");
        await using var database = Context(connection);
        Assert.Equal(
            2,
            await database.DeleteProcessedAsync(
                "render",
                "exports",
                Cutoff.ToOffset(TimeSpan.FromHours(3)),
                2,
                Token
            )
        );
        Assert.Equal(
            ids[2],
            (await database.Set<InboxRow>().AsNoTracking().SingleAsync(Token)).MessageId
        );
        Assert.Equal(1, await database.DeleteProcessedAsync("render", "exports", Cutoff, 2, Token));
        Assert.Equal(0, await database.DeleteProcessedAsync("render", "exports", Cutoff, 2, Token));
    }

    [Fact]
    public async Task InboxRedrive_WithTheDeletedReceiptsId_IsNotAppliedToTheRecreatedReceipt()
    {
        string connection = await DatabaseAsync(postgres);
        var scenario = new HandlerScenario
        {
            OnHandle = (_, _, _) => throw new IOException("requires repair"),
        };
        var services = Services(connection, scenario);
        services.AddSingleton(
            new FailureScenario { Decide = _ => new FailureDecision.DeadLetter("review") }
        );
        services.AddInboxFailurePolicy<InboxConsumer, ScenarioPolicy>();
        services.AddPostgresInboxDeadLetters<InboxConsumer>(Inbox);
        await using var provider = services.BuildServiceProvider();
        var message = Message();
        await ReceiveAsync(provider, message);
        Assert.Equal(InboxProcessingResult.FailureRecorded, await ProcessAsync(provider));
        await using var scope = provider.CreateAsyncScope();
        var letters = scope.ServiceProvider.InboxDeadLetters<InboxConsumer>();
        var original = (await letters.GetAsync("render", "exports", message.MessageId, Token))!;
        Assert.Equal(
            DeadLetterRedriveResult.Redriven,
            await letters.RedriveAsync(
                "render",
                "exports",
                message.MessageId,
                original.ReceiptId,
                original.Revision,
                Token
            )
        );
        scenario.OnHandle = null;
        Assert.Equal(InboxProcessingResult.Processed, await ProcessAsync(provider));
        await SqlAsync(connection, "UPDATE receiver.inbox SET processed_at = '2020-01-01Z'");
        await using var maintenance = Context(connection);
        Assert.Equal(
            1,
            await maintenance.DeleteProcessedAsync("render", "exports", Cutoff, 1, Token)
        );
        Assert.Equal(InboxReceiveResult.Queued, await ReceiveAsync(provider, message));
        scenario.OnHandle = (_, _, _) =>
            throw new IOException("later receipt requires a new decision");
        Assert.Equal(InboxProcessingResult.FailureRecorded, await ProcessAsync(provider));
        var recreated = (await letters.GetAsync("render", "exports", message.MessageId, Token))!;
        Assert.Equal(original.Revision, recreated.Revision);
        Assert.NotEqual(original.ReceiptId, recreated.ReceiptId);
        Assert.NotEqual(Guid.Empty, recreated.ReceiptId);
        Assert.Equal(
            DeadLetterRedriveResult.NotApplied,
            await letters.RedriveAsync(
                "render",
                "exports",
                message.MessageId,
                original.ReceiptId,
                original.Revision,
                Token
            )
        );
        Assert.Equal(
            DeadLetterRedriveResult.Redriven,
            await letters.RedriveAsync(
                "render",
                "exports",
                message.MessageId,
                recreated.ReceiptId,
                recreated.Revision,
                Token
            )
        );
        Assert.Equal(
            DeadLetterRedriveResult.NotApplied,
            await letters.RedriveAsync(
                "render",
                "exports",
                message.MessageId,
                recreated.ReceiptId,
                recreated.Revision,
                Token
            )
        );
        await using var fresh = Context(connection);
        var row = await fresh.Set<InboxRow>().SingleAsync(Token);
        Assert.Equal(recreated.ReceiptId, row.ReceiptId);
        Assert.Equal(1, row.FailureCount);
        Assert.Equal(1, row.RedriveCount);
        Assert.Equal(0, row.FailuresSinceRedrive);
    }
}
