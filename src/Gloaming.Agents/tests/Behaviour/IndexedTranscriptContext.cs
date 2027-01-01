using System.Data.Common;
using Gloaming.Conversations.EntityFrameworkCore;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Gloaming.Agents.Behaviour;

// A consumer that adds the index for a removal, as the package's README shows it.
public sealed class IndexedTranscriptContext(DbContextOptions<IndexedTranscriptContext> options)
    : DbContext(options)
{
    public const string Index = "ix_conversation_entries_occurred_at";

    public static async Task<string> CreateAsync(
        TestDatabase provider,
        CancellationToken cancellationToken
    )
    {
        string connection = await provider.CreateDatabaseAsync(cancellationToken);
        var options = provider.Use(
            new DbContextOptionsBuilder<IndexedTranscriptContext>(),
            connection
        );
        await using var database = new IndexedTranscriptContext(options.Options);
        await database.Database.EnsureCreatedAsync(cancellationToken);
        return connection;
    }

    // Runs one removal in a transaction that is rolled back, and gives its statement to the caller
    // to run instead.
    public static async Task ExplainRemovalAsync(
        TestDatabase provider,
        string connection,
        DateTimeOffset occurredBefore,
        int batchSize,
        Func<DbCommand, Task> run,
        CancellationToken cancellationToken
    )
    {
        var options = provider
            .Use(new DbContextOptionsBuilder<IndexedTranscriptContext>(), connection)
            .AddInterceptors(new RunInstead(run));
        await using var database = new IndexedTranscriptContext(options.Options);
        await using var transaction = await database.Database.BeginTransactionAsync(
            cancellationToken
        );
        await ConversationTranscriptRetention.DeleteBatchAsync(
            database,
            "demo",
            occurredBefore,
            batchSize,
            cancellationToken
        );
        await transaction.RollbackAsync(cancellationToken);
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        var entry = modelBuilder.ConfigureConversationTranscript("documents");
        entry
            .HasIndex(x => new
            {
                x.PartitionKey,
                x.OccurredAt,
                x.Sequence,
            })
            .HasDatabaseName(Index);
        modelBuilder.ConfigureConversationHeads("documents");
    }

    private sealed class RunInstead(Func<DbCommand, Task> run) : DbCommandInterceptor
    {
        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            await run(command);
            return InterceptionResult<int>.SuppressWithResult(0);
        }
    }
}
