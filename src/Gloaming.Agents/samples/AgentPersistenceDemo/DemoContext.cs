using Gloaming.Agents.EntityFrameworkCore;
using Gloaming.Agents.Workflows.EntityFrameworkCore;
using Gloaming.Conversations.EntityFrameworkCore;
using Gloaming.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Samples.AgentPersistenceDemo;

public sealed class DemoContext(DbContextOptions<DemoContext> options, string partition = "demo")
    : DbContext(options)
{
    // The partitioned-records guard resolves no scoped service, so one provider serves every context.
    private static readonly ServiceProvider Capabilities = new ServiceCollection()
        .AddPartitionedRecordsSaveGuard<DemoContext>(database => database.Partition)
        .BuildServiceProvider();

    public string Partition { get; } = partition;

    // Creates the contexts the agent stores write through.
    public IDbContextFactory<DemoContext> Contexts { get; } =
        new DemoContextFactory(options, partition);

    public static DemoContext Open(string connection, string partition = "demo") =>
        new(Options(connection), partition);

    public static DbContextOptions<DemoContext> Options(
        string connection,
        params IInterceptor[] interceptors
    ) => Options(options => options.UseNpgsql(connection), interceptors);

    // Every runtime context saves through the save coordinator. Options may be shared: the save
    // coordinator keeps each context's operation apart. Extra interceptors run after it. The
    // sample runs on PostgreSQL; its proofs select SQL Server or SQLite through useDatabase.
    public static DbContextOptions<DemoContext> Options(
        Action<DbContextOptionsBuilder> useDatabase,
        params IInterceptor[] interceptors
    )
    {
        ArgumentNullException.ThrowIfNull(useDatabase);

        var options = new DbContextOptionsBuilder<DemoContext>();
        useDatabase(options);
        return options
            .UseGloamingSaveCoordinator<DemoContext>(Capabilities)
            .AddInterceptors(interceptors)
            .Options;
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.ConfigureAgentHistory("documents");
        modelBuilder.ConfigureAgentCheckpoints("documents");
        modelBuilder.ConfigureConversationTranscript("documents");
        var head = modelBuilder.Entity<DocumentHead>();
        head.ToTable("document_heads", "documents");
        head.HasKey(x => x.Id);
        head.Property(x => x.Version).IsConcurrencyToken();
    }
}

public sealed class DocumentHead
{
    public string Id { get; init; } = "document";
    public long Version { get; set; } = 1;
    public string SessionId { get; set; } = "";
    public string CheckpointId { get; set; } = "";
    public string RequestId { get; set; } = "";
    public string Proposal { get; set; } = "";
    public string? Accepted { get; set; }
}
