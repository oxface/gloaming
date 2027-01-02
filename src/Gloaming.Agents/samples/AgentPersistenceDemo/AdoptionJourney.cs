using Gloaming.Agents.EntityFrameworkCore;
using Gloaming.Agents.Workflows.EntityFrameworkCore;
using Gloaming.Conversations.EntityFrameworkCore;
using Gloaming.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Samples.AgentPersistenceDemo;

public static class AdoptionJourney
{
    public static Task RunJourneyAsync(
        string connection,
        CancellationToken cancellationToken = default
    ) => RunJourneyAsync(options => options.UseNpgsql(connection), LockAsync, cancellationToken);

    // Each transaction of the journey takes lockDocument before it reads or writes the document.
    public static async Task RunJourneyAsync(
        Action<DbContextOptionsBuilder> useDatabase,
        Func<DemoContext, CancellationToken, Task> lockDocument,
        CancellationToken cancellationToken = default
    )
    {
        var client = new RecordingClient();
        await using var services = Services(useDatabase, client);
        await using (var scope = services.CreateAsyncScope())
        {
            // Disposable proof setup only. Real modules own versioned migrations and grants.
            await scope
                .ServiceProvider.GetRequiredService<DemoContext>()
                .Database.EnsureCreatedAsync(cancellationToken);
        }

        await InTransactionAsync(editor =>
            editor.StartAsync(new DraftInput("Original context"), cancellationToken)
        );
        await InTransactionAsync(editor =>
            editor.RefineAsync("Refine the document", cancellationToken)
        );
        // A real application keeps this state for days, and removes it in a job.
        await InTransactionAsync(editor =>
            editor.RemoveOldStateAsync(DateTimeOffset.UtcNow, cancellationToken)
        );
        int calls = client.Inputs.Count;
        await InTransactionAsync(editor => editor.AcceptAsync(cancellationToken));

        await using var fresh = services.CreateAsyncScope();
        var stored = fresh.ServiceProvider.GetRequiredService<DemoContext>();
        var head = await stored.Set<DocumentHead>().SingleAsync(cancellationToken);
        int snapshots = await stored.Set<AgentHistorySnapshot>().CountAsync(cancellationToken);
        int proposals = await fresh
            .ServiceProvider.GetRequiredService<DocumentEditor>()
            .CountProposalsAsync(cancellationToken);
        if (
            calls != 2
            || client.Inputs.Count != calls
            || !client.Inputs[1].Contains("Original context", StringComparison.Ordinal)
            || head.Accepted != "Draft: Refine the document"
            || proposals != 2
            || snapshots != 1
        )
            throw new InvalidOperationException(
                "The committed native recovery journey did not preserve its expected result."
            );

        // Each step is an operation with a scope of its own, as a request would have.
        async Task InTransactionAsync(Func<DocumentEditor, Task> step)
        {
            await using var scope = services.CreateAsyncScope();
            var database = scope.ServiceProvider.GetRequiredService<DemoContext>();
            await using var transaction = await database.Database.BeginTransactionAsync(
                cancellationToken
            );
            await lockDocument(database, cancellationToken);
            await step(scope.ServiceProvider.GetRequiredService<DocumentEditor>());
            await database.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
    }

    private static ServiceProvider Services(
        Action<DbContextOptionsBuilder> useDatabase,
        RecordingClient client
    )
    {
        var services = new ServiceCollection();
        // Registers the scoped context too. The scoped factory gives the stores' contexts the services
        // of the same operation.
        services.AddDbContextFactory<DemoContext>(useDatabase, ServiceLifetime.Scoped);
        services.AddPartitionedRecordsSaveGuard<DemoContext>(database => database.Partition);
        services.AddAgentHistory<DemoContext>();
        services.AddAgentCheckpoints<DemoContext>();
        services.AddConversationTranscript<DemoContext>();
        services.AddSingleton(client);
        services.AddScoped<DocumentEditor>();
        return services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
        );
    }

    // Consumer-selected lock namespace for this one-document proof, not a library lock protocol.
    public const long LockKey = 48201029;

    // Serializes this document's writers until the caller's transaction ends. A wait that times
    // out or is cancelled fails the statement, before the protected work starts.
    public static Task LockAsync(
        DemoContext database,
        CancellationToken cancellationToken = default
    ) =>
        database.Database.ExecuteSqlAsync(
            $"SELECT pg_advisory_xact_lock({LockKey})",
            cancellationToken
        );
}
