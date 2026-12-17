using System.Text.Json;
using System.Text.Json.Serialization;
using Gloaming.EntityFrameworkCore;
using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Messaging.Hosting;
using Gloaming.Messaging.Postgres;
using Gloaming.Messaging.TestSupport;
using Gloaming.Messaging.Workflows;
using Gloaming.Messaging.Workflows.EntityFrameworkCore;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Messaging.WorkflowPostgres.Tests;

// Tenantless ordinary application: an existing resource takes an inspection branch and is never released.
public sealed record SetupWorkspace(string Name, Guid? ExistingResource = null);

public sealed record WorkspaceState(Guid ResourceId, bool Created, string Phase)
{
    public string? Marker { get; set; }
}

public sealed record ResourceReply(
    [property: JsonRequired] Guid ResourceId,
    [property: JsonRequired] bool Succeeded
);

public sealed record RetryRelease;

public sealed class WorkspaceMethods
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    internal List<string> Invocations { get; } = [];
    internal bool InvalidRequest { get; set; }
    internal bool ThrowAfterCandidateMutation { get; set; }

    internal WorkflowDefinition<SetupWorkspace, WorkspaceState> Define(
        int version = 1,
        string type = "workspace"
    ) =>
        new WorkflowBuilder<SetupWorkspace, WorkspaceState>(type, version, Json)
            .StartWith(Start)
            .OnReply<ResourceReply>("created", "resource.created", 1, Created)
            .OnReply<ResourceReply>("inspected", "resource.inspected", 1, Inspected)
            .OnReply<ResourceReply>("activated", "resource.activated", 1, Activated)
            .OnReply<ResourceReply>("released", "resource.released", 1, Released)
            .OnSignal<RetryRelease>("retry-release", Retry)
            .Build();

    private WorkflowTurn<WorkspaceState> Start(WorkflowContext context, SetupWorkspace input)
    {
        Invocations.Add("start");
        var state = new WorkspaceState(
            input.ExistingResource ?? Guid.NewGuid(),
            input.ExistingResource is null,
            "pending"
        );
        return Request(
            context,
            state,
            state.Created ? "create" : "inspect",
            state.Created ? "created" : "inspected"
        );
    }

    private WorkflowTurn<WorkspaceState> Created(
        WorkflowContext context,
        WorkspaceState state,
        ResourceReply reply
    )
    {
        Invocations.Add("created");
        Validate(state, reply);
        if (ThrowAfterCandidateMutation)
        {
            state.Marker = "changed";
            throw new InvalidOperationException(
                "Consumer method failed after changing its detached candidate."
            );
        }

        return reply.Succeeded
            ? Request(context, state, "activate", "activated")
            : WorkflowTurn<WorkspaceState>.Complete(state with { Phase = "create-refused" });
    }

    private WorkflowTurn<WorkspaceState> Inspected(
        WorkflowContext context,
        WorkspaceState state,
        ResourceReply reply
    )
    {
        Invocations.Add("inspected");
        Validate(state, reply);
        return reply.Succeeded
            ? Request(context, state, "activate", "activated")
            : WorkflowTurn<WorkspaceState>.Complete(state with { Phase = "inspect-refused" });
    }

    private WorkflowTurn<WorkspaceState> Activated(
        WorkflowContext context,
        WorkspaceState state,
        ResourceReply reply
    )
    {
        Invocations.Add("activated");
        Validate(state, reply);
        if (reply.Succeeded)
            return WorkflowTurn<WorkspaceState>.Complete(state with { Phase = "ready" });

        return state.Created
            ? Request(context, state, "release", "released")
            : WorkflowTurn<WorkspaceState>.Complete(state with { Phase = "activation-refused" });
    }

    private WorkflowTurn<WorkspaceState> Released(
        WorkflowContext context,
        WorkspaceState state,
        ResourceReply reply
    )
    {
        Invocations.Add("released");
        Validate(state, reply);
        return reply.Succeeded
            ? WorkflowTurn<WorkspaceState>.Complete(state with { Phase = "compensated" })
            : WorkflowTurn<WorkspaceState>.WaitForInput(
                state with
                {
                    Phase = "release-refused",
                },
                "retry-release"
            );
    }

    private WorkflowTurn<WorkspaceState> Retry(
        WorkflowContext context,
        WorkspaceState state,
        RetryRelease signal
    )
    {
        Invocations.Add("retry");
        return Request(context, state, "release", "released");
    }

    private WorkflowTurn<WorkspaceState> Request(
        WorkflowContext context,
        WorkspaceState state,
        string action,
        string continueAt
    ) =>
        WorkflowTurn<WorkspaceState>.Request(
            state with
            {
                Phase = action,
            },
            OutgoingMessage.FromPayload(
                InvalidRequest ? Guid.NewGuid() : context.CommandId,
                "resource." + action,
                "resource." + action,
                1,
                new { state.ResourceId },
                Json,
                context.Key.TenantKey,
                context.Key.Id.ToString("D"),
                context.CauseMessageId?.ToString("D")
            ),
            continueAt
        );

    private static void Validate(WorkspaceState state, ResourceReply reply)
    {
        if (state.ResourceId != reply.ResourceId)
            throw new InvalidDataException("Outcome belongs to another business resource.");
    }
}

public sealed class WorkflowDatabase(DbContextOptions<WorkflowDatabase> options)
    : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.ConfigureWorkflows("operations", "processes", "jsonb");
        modelBuilder.MapOutboxRows("operations", "outgoing");
        modelBuilder.MapInboxRows("operations", "incoming");
    }
}

internal sealed class WorkspaceReplies(
    WorkflowDatabase database,
    IWorkflow<SetupWorkspace, WorkspaceState> workflow
) : EfInboxHandler<WorkflowDatabase>(database)
{
    protected override async Task HandleAsync(
        IncomingMessage message,
        System.Data.Common.DbTransaction transaction,
        CancellationToken cancellationToken
    ) =>
        _ = await workflow.HandleReplyAsync(
            new(Guid.Parse(message.CorrelationId!), message.TenantKey),
            message,
            cancellationToken
        );
}

internal static class WorkflowProof
{
    internal const string FailedState = "Dispose failed workflow operation state before recovery.";

    internal const string Discarded =
        "Discard a failed capability operation; nested saving is unsupported.";

    // The guards resolve no scoped service, so one provider serves every context. The workflow
    // guard is registered first, so it judges a save before the outbox and inbox guards.
    private static readonly ServiceProvider Capabilities = Validation(new ServiceCollection())
        .BuildServiceProvider();

    internal const string Requirement =
        "Use the original active native transaction, with no ambient or enlisted transaction, for workflow operations.";

    internal static CancellationToken Token => TestContext.Current.CancellationToken;

    // The provided outbox and inbox tables, created beside the workflow table in each test database.
    internal static readonly StorageTable OutboxTable = new("operations", "outgoing");
    internal static readonly StorageTable InboxTable = new("operations", "incoming");

    internal static async Task<string> RejectedSave(WorkflowDatabase db, bool asynchronous) =>
        (
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                asynchronous ? db.SaveChangesAsync(Token) : Task.FromResult(db.SaveChanges())
            )
        ).Message;

    // A failed operation leaves every loaded row as it was read.
    internal static void AssertNothingTrackedChanged(WorkflowDatabase db)
    {
        db.ChangeTracker.DetectChanges();
        Assert.All(db.ChangeTracker.Entries(), entry =>
            Assert.Equal(EntityState.Unchanged, entry.State)
        );
    }

    // Each context gets its own options, and so its own save coordinator.
    internal static WorkflowDatabase Context(string connection) =>
        new(
            new DbContextOptionsBuilder<WorkflowDatabase>()
                .UseNpgsql(connection)
                .ConfigureGloamingCapabilities<WorkflowDatabase>(Capabilities)
                .Options
        );

    internal static IServiceCollection Validation(IServiceCollection services) =>
        services.AddWorkflowValidation<WorkflowDatabase>();

    internal static IWorkflow<SetupWorkspace, WorkspaceState> Runner(
        WorkflowDatabase db,
        WorkspaceMethods methods,
        int version = 1
    ) =>
        new EfWorkflow<WorkflowDatabase, SetupWorkspace, WorkspaceState>(
            db,
            new PostgresOutbox<WorkflowDatabase>(OutboxTable),
            methods.Define(version)
        );

    internal static async Task<string> Database(PostgreSqlFixture fixture)
    {
        var connection = await fixture.CreateDatabaseAsync(Token);
        await using var db = Context(connection);
        await db.Database.EnsureCreatedAsync(Token);
        await db.CreateOutboxAsync(OutboxTable, Token);
        await db.CreateInboxAsync(InboxTable, Token);
        return connection;
    }

    internal static ServiceProvider Provider(string connection, WorkspaceMethods methods)
    {
        var services = new ServiceCollection();
        Validation(services);
        services.AddDbContext<WorkflowDatabase>(
            (resolved, options) =>
                options
                    .UseNpgsql(connection)
                    .ConfigureGloamingCapabilities<WorkflowDatabase>(resolved)
        );
        services.AddPostgresOutbox<WorkflowDatabase>(OutboxTable);
        services.AddPostgresInbox<WorkflowDatabase>(InboxTable);
        services.AddPostgresInboxProcessor<WorkflowDatabase>(
            InboxTable,
            new(TimeSpan.FromMilliseconds(1))
        );
        services.AddWorkflow<WorkflowDatabase, SetupWorkspace, WorkspaceState>(methods.Define());
        services.AddInboxHandler<WorkflowDatabase, WorkspaceReplies>("workspace-replies");
        return services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
        );
    }

    internal static async Task<WorkflowSnapshot<WorkspaceState>> Start(
        string connection,
        WorkspaceMethods methods,
        WorkflowKey key,
        SetupWorkspace? input = null
    )
    {
        await using var db = Context(connection);
        await using var tx = await db.Database.BeginTransactionAsync(Token);
        var snapshot = await Runner(db, methods).StartAsync(key, input ?? new("workspace"), Token);
        await db.SaveChangesAsync(Token);
        await tx.CommitAsync(Token);
        return snapshot;
    }

    internal static IncomingMessage Reply(
        WorkflowSnapshot<WorkspaceState> snapshot,
        bool success,
        Guid? id = null
    ) =>
        new(
            id ?? Guid.NewGuid(),
            "resources",
            "resource." + snapshot.ContinuationName,
            1,
            JsonSerializer.SerializeToElement(
                new ResourceReply(snapshot.State.ResourceId, success),
                WorkspaceMethods.Json
            ),
            snapshot.Key.TenantKey,
            snapshot.Key.Id.ToString("D"),
            snapshot.PendingCommandId!.Value.ToString("D")
        );

    internal static async Task<WorkflowSnapshot<WorkspaceState>> Continue(
        string connection,
        WorkspaceMethods methods,
        WorkflowSnapshot<WorkspaceState> snapshot,
        bool success
    )
    {
        await using var db = Context(connection);
        await using var tx = await db.Database.BeginTransactionAsync(Token);
        var next = await Runner(db, methods)
            .HandleReplyAsync(snapshot.Key, Reply(snapshot, success), Token);
        await db.SaveChangesAsync(Token);
        await tx.CommitAsync(Token);
        return next;
    }

    internal static async Task Receive(ServiceProvider provider, IncomingMessage reply)
    {
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<WorkflowDatabase>();
        await using var tx = await db.Database.BeginTransactionAsync(Token);
        await scope
            .ServiceProvider.GetRequiredService<IInbox<WorkflowDatabase>>()
            .ReceiveAsync(tx.GetDbTransaction(), "workspace-replies", reply, Token);
        await tx.CommitAsync(Token);
    }

    internal static async Task<InboxProcessingResult> Process(ServiceProvider provider)
    {
        await using var scope = provider.CreateAsyncScope();
        return await scope.ServiceProvider.ProcessNextAsync<WorkflowDatabase>(
            "workspace-replies",
            Token
        );
    }
}
