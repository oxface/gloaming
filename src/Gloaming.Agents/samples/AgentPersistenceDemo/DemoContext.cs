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
    // For a context that no container builds, as in most of the sample's proofs. The guard resolves no
    // scoped service, so one provider serves every context.
    private static readonly ServiceProvider Capabilities = new ServiceCollection()
        .AddPartitionedRecordsSaveGuard<DemoContext>(database => database.Partition)
        .BuildServiceProvider();

    public string Partition { get; } = partition;

    // Creates the contexts the agent stores write through, where no container registers a factory.
    public IDbContextFactory<DemoContext> Contexts { get; } =
        new DemoContextFactory(options, partition);

    public static DemoContext Open(string connection, string partition = "demo") =>
        new(Options(connection), partition);

    public static DbContextOptions<DemoContext> Options(
        string connection,
        params IInterceptor[] interceptors
    ) => Options(options => options.UseNpgsql(connection), interceptors);

    // Options for a context that no container builds: it saves through the save coordinator too. They
    // may be shared: the save coordinator keeps each context's operation apart. Extra interceptors
    // run after it. The sample runs on PostgreSQL; its proofs select SQL Server or SQLite through
    // useDatabase.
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
