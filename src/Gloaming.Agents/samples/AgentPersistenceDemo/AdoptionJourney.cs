using System.Text.Json;
using Gloaming.Agents.Workflows;
using Gloaming.Agents.Workflows.EntityFrameworkCore;
using Gloaming.Conversations.EntityFrameworkCore;
using Microsoft.Agents.AI.Workflows;
using Microsoft.EntityFrameworkCore;

namespace AgentPersistenceDemo;

public static class AdoptionJourney
{
    public static Task RunJourneyAsync(
        string connection,
        CancellationToken cancellationToken = default
    ) => RunJourneyAsync(DemoContext.Options(connection), cancellationToken);

    public static async Task RunJourneyAsync(
        DbContextOptions<DemoContext> options,
        CancellationToken cancellationToken = default
    )
    {
        var client = new RecordingClient();
        await using (var database = new DemoContext(options))
        {
            // Disposable proof setup only. Real modules own versioned migrations and grants.
            await database.Database.EnsureCreatedAsync(cancellationToken);
            await using var transaction = await database.Database.BeginTransactionAsync(
                cancellationToken
            );
            await LockAsync(database, cancellationToken);
            var head = new DocumentHead();
            database.Add(head);
            var events = await NativeWorkflowExecution.StartAsync(
                DemoWorkflow.Build(database, client),
                new DraftInput("Original context"),
                Manager(database, cancellationToken),
                cancellationToken: cancellationToken
            );
            DemoWorkflow.Capture(head, events);
            await Transcript(database)
                .AppendAsync(
                    Guid.NewGuid(),
                    "proposal",
                    2,
                    JsonSerializer.SerializeToElement(new { text = head.Proposal }),
                    DateTimeOffset.UtcNow,
                    cancellationToken
                );
            await database.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }

        await using (var database = new DemoContext(options))
        {
            await using var transaction = await database.Database.BeginTransactionAsync(
                cancellationToken
            );
            await LockAsync(database, cancellationToken);
            var head = await database.Set<DocumentHead>().SingleAsync(cancellationToken);
            var events = await NativeWorkflowExecution.ResumeAsync<ReviewRequest, ReviewResponse>(
                DemoWorkflow.Build(database, client),
                new(head.SessionId, head.CheckpointId),
                Manager(database, cancellationToken),
                head.RequestId,
                new(false, "Refine the document"),
                cancellationToken: cancellationToken
            );
            DemoWorkflow.Capture(head, events);
            await Transcript(database)
                .AppendAsync(
                    Guid.NewGuid(),
                    "proposal",
                    2,
                    JsonSerializer.SerializeToElement(new { text = head.Proposal }),
                    DateTimeOffset.UtcNow,
                    cancellationToken
                );
            await database.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }

        int calls = client.Inputs.Count;
        await using (var database = new DemoContext(options))
        {
            await using var transaction = await database.Database.BeginTransactionAsync(
                cancellationToken
            );
            await LockAsync(database, cancellationToken);
            var head = await database.Set<DocumentHead>().SingleAsync(cancellationToken);
            var events = await NativeWorkflowExecution.ResumeAsync<ReviewRequest, ReviewResponse>(
                DemoWorkflow.Build(database, client),
                new(head.SessionId, head.CheckpointId),
                Manager(database, cancellationToken),
                head.RequestId,
                new(true),
                cancellationToken: cancellationToken
            );
            head.Accepted = (string)events.OfType<WorkflowOutputEvent>().Single().Data!;
            await database.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }

        await using var fresh = new DemoContext(options);
        if (
            calls != 2
            || client.Inputs.Count != calls
            || !client.Inputs[1].Contains("Original context", StringComparison.Ordinal)
            || (await fresh.Set<DocumentHead>().SingleAsync(cancellationToken)).Accepted
                != "Draft: Refine the document"
            || (await Transcript(fresh).ReadAsync(cancellationToken: cancellationToken)).Count != 2
        )
            throw new InvalidOperationException(
                "The committed native recovery journey did not preserve its expected result."
            );
    }

    public static CheckpointManager Manager(
        DemoContext database,
        CancellationToken cancellationToken = default
    ) =>
        NativeWorkflowExecution.Checkpoints(
            new EfCheckpointStore<DemoContext>(
                database,
                database.Contexts,
                database.Partition,
                "document",
                cancellationToken: cancellationToken
            )
        );

    public static EfConversationTranscript<DemoContext> Transcript(DemoContext database) =>
        new(database, database.Contexts, database.Partition, "document");

    // Consumer-selected lock namespace for this one-document proof, not a library lock protocol.
    // The statements below name it literally.
    public const long LockKey = 48201029;

    // Serializes this document's writers until the caller's transaction ends, or fails before the
    // protected work starts. The sample runs on PostgreSQL; its proofs also run it on SQL Server
    // and SQLite.
    public static Task LockAsync(
        DemoContext database,
        CancellationToken cancellationToken = default
    ) =>
        database.Database.ProviderName switch
        {
            // A wait that times out or is cancelled fails the statement.
            "Npgsql.EntityFrameworkCore.PostgreSQL" => database.Database.ExecuteSqlRawAsync(
                "SELECT pg_advisory_xact_lock(48201029)",
                cancellationToken
            ),
            "Microsoft.EntityFrameworkCore.SqlServer" => SqlServerLockAsync(
                database,
                cancellationToken
            ),
            // EF's SQLite provider begins IMMEDIATE transactions, which already hold the
            // database's single write lock until they end.
            "Microsoft.EntityFrameworkCore.Sqlite" => Task.CompletedTask,
            var provider => throw new NotSupportedException(
                $"The sample has no document lock for {provider}."
            ),
        };

    // sp_getapplock reports a refused lock as a negative return value rather than an error (-1
    // timeout, -2 cancelled, -3 deadlock victim, -999 call error), so the caller's work would
    // otherwise run unlocked.
    private static async Task SqlServerLockAsync(
        DemoContext database,
        CancellationToken cancellationToken
    )
    {
        // Not composed, so the batch runs as written inside the context's transaction.
        var granted = (
            await database
                .Database.SqlQueryRaw<int>(
                    """
                    DECLARE @result int;
                    EXEC @result = sp_getapplock @Resource = N'48201029', @LockMode = N'Exclusive',
                        @LockOwner = N'Transaction';
                    SELECT @result AS [Value]
                    """
                )
                .ToListAsync(cancellationToken)
        ).Single();
        if (granted < 0)
            throw new InvalidOperationException(
                $"SQL Server refused the document lock: sp_getapplock returned {granted}."
            );
    }
}
