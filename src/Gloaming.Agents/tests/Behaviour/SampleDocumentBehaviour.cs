using System.Text.Json;
using Gloaming.Agents.EntityFrameworkCore;
using Gloaming.Agents.Workflows;
using Gloaming.Agents.Workflows.EntityFrameworkCore;
using Gloaming.Samples.AgentPersistenceDemo;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using DemoProgram = Gloaming.Samples.AgentPersistenceDemo.AdoptionJourney;

namespace Gloaming.Agents.Behaviour;

// The sample's document: its journey, a rolled-back turn, and the lock that serializes its writers.
public abstract class SampleDocumentBehaviour(TestDatabase provider) : PersistenceProof(provider)
{
    [Fact]
    public async Task ReconstructedWorkflow_RefinedThenAccepted_KeepsContextAndAcceptsWithoutAModelCall()
    {
        await DemoProgram.RunJourneyAsync(Options(await DatabaseAsync()), LockDocumentAsync, Token);
    }

    [Fact]
    public async Task StoreWritesAndDocumentHead_WhenTheCallerRollsBack_LeaveNoRows()
    {
        var connection = await DatabaseAsync();
        await using (var database = Open(connection))
        {
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            var head = new DocumentHead();
            database.Add(head);
            var events = await NativeWorkflowExecution.StartAsync(
                DemoWorkflow.Build(database, new RecordingClient()),
                new DraftInput("uncommitted"),
                DemoProgram.Checkpoints(database, Token),
                cancellationToken: Token
            );
            DemoWorkflow.Capture(head, events);
            await DemoProgram
                .Transcript(database)
                .AppendAsync(
                    Guid.NewGuid(),
                    "proposal",
                    3,
                    JsonSerializer.SerializeToElement(head.Proposal),
                    DateTimeOffset.UtcNow,
                    Token
                );
            await transaction.RollbackAsync(Token);
        }

        await using var fresh = Open(connection);
        Assert.Empty(await fresh.Set<AgentHistorySnapshot>().ToArrayAsync(Token));
        Assert.Empty(await fresh.Set<AgentCheckpoint>().ToArrayAsync(Token));
        Assert.Empty(await DemoProgram.Transcript(fresh).ReadAsync(cancellationToken: Token));
        Assert.Empty(await fresh.Set<DocumentHead>().ToArrayAsync(Token));
        await DemoProgram.RunJourneyAsync(Options(connection), LockDocumentAsync, Token);
    }

    // The library owns no lock: this is the one proof of the consumer pattern the Agents READMEs
    // document, run through the sample's lock on PostgreSQL and each other suite's own.
    [Fact]
    public async Task SecondWriter_WhileTheSampleDocumentLockIsHeld_IsAdmittedOnlyAfterTheCommit()
    {
        var connection = await DatabaseAsync();
        await using var first = Open(connection);
        await using var firstTransaction = await first.Database.BeginTransactionAsync(Token);
        await LockDocumentAsync(first, Token);
        await AssertSecondWriterRefusedAsync(connection);

        var one = await new EfCheckpointStore<DemoContext>(
            first,
            first.Contexts,
            "demo",
            "document",
            cancellationToken: Token
        ).CreateCheckpointAsync("session", JsonSerializer.SerializeToElement("first"));
        await DemoProgram
            .Transcript(first)
            .AppendAsync(
                Guid.NewGuid(),
                "message",
                1,
                JsonSerializer.SerializeToElement("first"),
                DateTimeOffset.UtcNow,
                Token
            );
        await firstTransaction.CommitAsync(Token);
        await using var second = Open(connection);
        await using var secondTransaction = await second.Database.BeginTransactionAsync(Token);
        await LockDocumentAsync(second, Token);
        // The second writer holds the released lock now.
        await AssertSecondWriterRefusedAsync(connection);

        var two = await new EfCheckpointStore<DemoContext>(
            second,
            second.Contexts,
            "demo",
            "document",
            cancellationToken: Token
        ).CreateCheckpointAsync("session", JsonSerializer.SerializeToElement("second"), one);
        await DemoProgram
            .Transcript(second)
            .AppendAsync(
                Guid.NewGuid(),
                "message",
                1,
                JsonSerializer.SerializeToElement("second"),
                DateTimeOffset.UtcNow,
                Token
            );
        await secondTransaction.CommitAsync(Token);
        await using var fresh = Open(connection);
        Assert.Equal(
            new[] { one.CheckpointId, two.CheckpointId },
            (
                await new EfCheckpointStore<DemoContext>(
                    fresh,
                    fresh.Contexts,
                    "demo",
                    "document",
                    cancellationToken: Token
                ).RetrieveIndexAsync("session")
            ).Select(x => x.CheckpointId)
        );
        Assert.Equal(
            new long[] { 1, 2 },
            (await DemoProgram.Transcript(fresh).ReadAsync(cancellationToken: Token)).Select(x =>
                x.Sequence
            )
        );
    }

    // Serializes a document's writers on this database until the caller's transaction ends.
    protected abstract Task LockDocumentAsync(
        DemoContext database,
        CancellationToken cancellationToken
    );

    // Another writer, started while a transaction holds the document, is refused once its bounded
    // wait elapses. Each suite says how its database refuses it.
    protected abstract Task AssertSecondWriterRefusedAsync(string connection);
}
