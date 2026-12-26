using System.Text.Json;
using Gloaming.Messaging.TestSupport;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Messaging.WorkflowBehaviour;

// The workflow behaviours every database keeps. A suite derives this class once with its EF
// provider and its Messaging storage package's workflow, outbox, intake and processing step over
// provided tables; xUnit runs the inherited cases under the derived class's name.
public abstract partial class WorkflowBehaviour(
    TestDatabase provider,
    string messagingSchema = "operations"
)
{
    protected StorageTable Processes { get; } = new(messagingSchema, "processes");

    protected StorageTable Outbox { get; } = new(messagingSchema, "outgoing");

    protected StorageTable Inbox { get; } = new(messagingSchema, "incoming");

    // The storage package's DDL for the three tables, as the consumer's migration runs it.
    protected abstract string MessagingTablesSql { get; }

    protected abstract IWorkflow<TStart, TState> CreateWorkflow<TStore, TStart, TState>(
        WorkflowDefinition<TStart, TState> definition
    )
        where TStart : class
        where TState : class;

    // Registers the outbox, intake and a processing step with a one-millisecond retry delay.
    protected abstract IServiceCollection AddMessaging<TStore>(IServiceCollection services);

    protected abstract IServiceCollection AddWorkflow<TStore, TStart, TState>(
        IServiceCollection services,
        WorkflowDefinition<TStart, TState> definition
    )
        where TStart : class
        where TState : class;

    protected static CancellationToken Token => TestContext.Current.CancellationToken;

    protected TestDatabase Provider => provider;

    protected WorkflowDatabase Context(string connection) =>
        new(Provider.Use(new DbContextOptionsBuilder<WorkflowDatabase>(), connection).Options);

    protected IWorkflow<SetupWorkspace, WorkspaceState> Runner(
        WorkspaceMethods methods,
        int version = 1
    ) => Runner(methods.Define(version));

    protected IWorkflow<TStart, TState> Runner<TStart, TState>(
        WorkflowDefinition<TStart, TState> definition
    )
        where TStart : class
        where TState : class => CreateWorkflow<WorkflowDatabase, TStart, TState>(definition);

    // Reads on the context's open transaction, or else on one of its own.
    protected static async Task<WorkflowSnapshot<TState>?> Read<TStart, TState>(
        DbContext db,
        IWorkflow<TStart, TState> workflow,
        WorkflowKey key
    )
        where TStart : class
        where TState : class
    {
        if (db.Database.CurrentTransaction is { } current)
            return await workflow.ReadAsync(current.GetDbTransaction(), key, Token);

        await using var tx = await db.Database.BeginTransactionAsync(Token);
        return await workflow.ReadAsync(tx.GetDbTransaction(), key, Token);
    }

    // A fresh database with the business table and the provided tables.
    protected async Task<string> Database()
    {
        string connection = await Provider.CreateDatabaseAsync(Token);
        await using (var db = Context(connection))
            await db.Database.EnsureCreatedAsync(Token);

        await using var tables = Provider.Connect(connection);
        await tables.OpenAsync(Token);
        await using var command = tables.CreateCommand();
        command.CommandText = MessagingTablesSql;
        await command.ExecuteNonQueryAsync(Token);
        return connection;
    }

    // Rows of a provided table matching a condition, read on the context's connection
    // and transaction.
    protected Task<int> Outgoing(DbContext db, string condition = "1 = 1") =>
        Count(db, Outbox, condition);

    protected Task<int> Incoming(DbContext db, string condition = "1 = 1") =>
        Count(db, Inbox, condition);

    protected Task<int> Stored(DbContext db, string condition = "1 = 1") =>
        Count(db, Processes, condition);

    // What a fresh context reads: the stored workflow, or none, and the outgoing request count.
    protected async Task AssertStored(
        string connection,
        WorkspaceMethods methods,
        WorkflowKey key,
        WorkflowSnapshot<WorkspaceState>? expected,
        int outgoing
    )
    {
        await using var observer = Context(connection);
        Assert.Equal(expected, await Read(observer, Runner(methods), key));
        Assert.Equal(outgoing, await Outgoing(observer));
    }

    private Task<int> Count(DbContext db, StorageTable table, string condition)
    {
        string sql =
            "SELECT CAST(COUNT(*) AS int) AS \"Value\" FROM "
            + Provider.Table(table.Schema, table.Name)
            + " WHERE "
            + condition;
        return db.Database.SqlQueryRaw<int>(sql).SingleAsync(Token);
    }

    // The message ID literal every database compares with its stored form, which on SQLite is
    // lowercase text.
    protected static string MessageId(Guid? id) => $"message_id = '{id:D}'";

    protected ServiceProvider Services(string connection, WorkspaceMethods methods)
    {
        var services = new ServiceCollection();
        services.AddDbContext<WorkflowDatabase>(options => Provider.Use(options, connection));
        AddMessaging<WorkflowDatabase>(services);
        AddWorkflow<WorkflowDatabase, SetupWorkspace, WorkspaceState>(services, methods.Define());
        services.AddInboxHandler<WorkflowDatabase, WorkspaceReplies>("workspace-replies");
        return services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
        );
    }

    protected async Task<WorkflowSnapshot<WorkspaceState>> Start(
        string connection,
        WorkspaceMethods methods,
        WorkflowKey key,
        SetupWorkspace? input = null
    )
    {
        await using var db = Context(connection);
        await using var tx = await db.Database.BeginTransactionAsync(Token);
        var snapshot = await Runner(methods)
            .StartAsync(tx.GetDbTransaction(), key, input ?? new("workspace"), Token);
        await tx.CommitAsync(Token);
        return snapshot;
    }

    protected static IncomingMessage Reply(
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

    protected async Task<WorkflowSnapshot<WorkspaceState>> Continue(
        string connection,
        WorkspaceMethods methods,
        WorkflowSnapshot<WorkspaceState> snapshot,
        bool success
    )
    {
        await using var db = Context(connection);
        await using var tx = await db.Database.BeginTransactionAsync(Token);
        var next = await Runner(methods)
            .HandleReplyAsync(tx.GetDbTransaction(), snapshot.Key, Reply(snapshot, success), Token);
        await tx.CommitAsync(Token);
        return next;
    }

    protected static async Task Receive(ServiceProvider services, IncomingMessage reply)
    {
        await using var scope = services.CreateAsyncScope();
        await scope.ServiceProvider.ReceiveAsync<WorkflowDatabase>(
            "workspace-replies",
            reply,
            Token
        );
    }

    // One processing step as the Hosting inbox worker runs it.
    protected static async Task<InboxProcessingResult> Process(ServiceProvider services)
    {
        await using var scope = services.CreateAsyncScope();
        return await scope.ServiceProvider.ProcessNextAsync<WorkflowDatabase>(
            "workspace-replies",
            Token
        );
    }
}
