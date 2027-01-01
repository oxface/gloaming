using System.Data.Common;
using System.Text.Json;
using Gloaming.Messaging.TestSupport;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Messaging.WorkflowBehaviour;

// What the shared workflow classes have in common: a database with the provided tables, single
// turns in transactions of their own, two turns that compete, and reads of the stored rows.
public abstract class WorkflowSuite(WorkflowHarness harness)
{
    protected static CancellationToken Token => TestContext.Current.CancellationToken;

    protected WorkflowHarness Harness => harness;

    protected TestDatabase Provider => harness.Provider;

    protected StorageTable Processes => harness.Processes;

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
        where TState : class =>
        harness.CreateWorkflow<WorkflowDatabase, TStart, TState>(definition);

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
        command.CommandText = harness.MessagingTablesSql;
        await command.ExecuteNonQueryAsync(Token);
        return connection;
    }

    // Rows of a provided table matching a condition, read on the context's connection
    // and transaction.
    protected Task<int> Outgoing(DbContext db, string condition = "1 = 1") =>
        Count(db, harness.Outbox, condition);

    protected Task<int> Incoming(DbContext db, string condition = "1 = 1") =>
        Count(db, harness.Inbox, condition);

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
        harness.AddMessaging<WorkflowDatabase>(services);
        harness.AddWorkflow<WorkflowDatabase, SetupWorkspace, WorkspaceState>(
            services,
            methods.Define()
        );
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
        return await scope.ServiceProvider.ProcessOneAsync<WorkflowDatabase>(
            "workspace-replies",
            Token
        );
    }

    // The role as an application resolves it. It holds only its table.
    protected IWorkflowRetention<WorkflowDatabase> Retention()
    {
        using var provider = harness
            .AddWorkflowRetention<WorkflowDatabase>(new ServiceCollection())
            .BuildServiceProvider();
        using var scope = provider.CreateScope();
        return scope.ServiceProvider.GetRequiredService<IWorkflowRetention<WorkflowDatabase>>();
    }

    // Starts a workflow that its first reply completes, and sets the time at which it did.
    protected async Task<WorkflowSnapshot<WorkspaceState>> Complete(
        string connection,
        WorkflowKey key,
        DateTimeOffset completedAt
    )
    {
        var methods = new WorkspaceMethods();
        var started = await Start(connection, methods, key);
        var completed = await Continue(connection, methods, started, false);
        Assert.Equal(WorkflowStatus.Completed, completed.Status);
        await SetCompletedAt(connection, key, completedAt);
        return completed;
    }

    protected async Task SetCompletedAt(
        string connection,
        WorkflowKey key,
        DateTimeOffset completedAt
    )
    {
        await using var owner = Provider.Connect(connection);
        await owner.OpenAsync(Token);
        await using var command = owner.CreateCommand();
        command.CommandText =
            $"UPDATE {Provider.Table(Processes.Schema, Processes.Name)} SET completed_at = @at WHERE id = '{key.Id:D}'";
        var at = command.CreateParameter();
        at.ParameterName = "at";
        at.Value = harness.Stored(completedAt);
        command.Parameters.Add(at);
        Assert.Equal(1, await command.ExecuteNonQueryAsync(Token));
    }

    // Whether each workflow is still stored, in the order of the keys.
    protected async Task<IReadOnlyList<bool>> AreStored(
        string connection,
        params WorkflowKey[] keys
    )
    {
        await using var observer = Context(connection);
        var stored = new bool[keys.Length];
        for (int index = 0; index < keys.Length; index++)
            stored[index] = await Stored(observer, $"id = '{keys[index].Id:D}'") == 1;

        return stored;
    }

    protected static OutgoingMessage Command(WorkflowContext context, SetupWorkspace input) =>
        OutgoingMessage.FromPayload(
            context.CommandId,
            "resource",
            "resource",
            1,
            input,
            WorkspaceMethods.Json,
            correlationId: context.Key.Id.ToString("D")
        );

    // The turn runs on its own connection string, which can name another login, and after a step
    // that prepares its transaction.
    protected async Task AssertTurnWaitsForAnOpenStart(
        string connection,
        string turnConnection,
        WorkflowKey key,
        bool signal,
        bool startCommits,
        Func<DbTransaction, Task>? prepareTurn = null
    )
    {
        var methods = new WorkspaceMethods { PauseAtStart = signal };
        var workflow = Runner(methods);
        var (_, turn) = await Compete(
            connection,
            turnConnection,
            startCommits,
            transaction => workflow.StartAsync(transaction, key, new("workspace"), Token),
            async (transaction, started) =>
            {
                if (prepareTurn is not null)
                    await prepareTurn(transaction);

                return signal
                    ? await workflow.SignalAsync(transaction, key, new RetryRelease(), Token)
                    : await workflow.HandleReplyAsync(
                        transaction,
                        key,
                        Reply(started, true),
                        Token
                    );
            }
        );

        if (!startCommits)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => turn);
            Assert.Equal(["start"], methods.Invocations);
            await AssertStored(connection, methods, key, null, 0);
            return;
        }

        var second = await turn;
        Assert.Equal(2, second.Version);
        await AssertStored(connection, methods, key, second, signal ? 1 : 2);
    }

    // Two operations, the first on a connection without EF and the second through a context: ends
    // the first transaction once the second operation waits for it. The second commits even
    // after a refusal, so anything a refused operation wrote would be stored.
    protected Task<(T First, Task<T> Competitor)> Compete<T>(
        string connection,
        bool firstCommits,
        Func<DbTransaction, Task<T>> operation
    ) =>
        Compete(connection, connection, firstCommits, operation, (transaction, _) =>
            operation(transaction)
        );

    private async Task<(T First, Task<T> Competitor)> Compete<T>(
        string connection,
        string competitorConnection,
        bool firstCommits,
        Func<DbTransaction, Task<T>> operation,
        Func<DbTransaction, T, Task<T>> competing
    )
    {
        await using var plain = Provider.Connect(connection);
        await plain.OpenAsync(Token);
        await using var open = await plain.BeginTransactionAsync(Token);
        var first = await operation(open);
        var competitor = Task.Run(
            async () =>
            {
                await using var db = Context(competitorConnection);
                await using var tx = await db.Database.BeginTransactionAsync(Token);
                try
                {
                    return await competing(tx.GetDbTransaction(), first);
                }
                finally
                {
                    await tx.CommitAsync(Token);
                }
            },
            Token
        );
        await harness.WaitUntilBlocked(connection, competitor);
        if (firstCommits)
            await open.CommitAsync(Token);
        else
            await open.RollbackAsync(Token);

        return (first, competitor.WaitAsync(TimeSpan.FromSeconds(30), Token));
    }
}
