using System.Collections.Concurrent;
using System.Data.Common;
using System.Text.Json;
using Gloaming.ActorIdentity;
using Gloaming.EntityFrameworkCore.Sqlite;
using Gloaming.Messaging;
using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Messaging.EntityFrameworkCore.Sqlite;
using Gloaming.Messaging.Hosting;
using Gloaming.Messaging.Sqlite;
using Gloaming.Messaging.TestSupport;
using Gloaming.Tenancy;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Gloaming.ContextCompositionTests;

// A scope's tenant and actor can be initialized once. Under the hosted worker a handler does that
// itself with a batch size above 1, because each delivery has a scope of its own.
public sealed class WorkerContextTests(SqliteFixture sqlite) : IClassFixture<SqliteFixture>
{
    private const string Subscription = "notes";

    private static readonly StorageTable Inbox = new("main", "inbox");
    private static readonly TimeSpan Idle = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan Failure = TimeSpan.FromMinutes(5);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TenantAndActor_InitializedByTheHandlerOfAWorkersStep_AreTheDeliverysOwn()
    {
        string connection = sqlite.CreateDatabase();
        var clock = new TimerSignallingTimeProvider();
        var logs = new RecordingLogs();
        var handled = new ConcurrentQueue<HandledDelivery>();
        var services = new ServiceCollection();
        logs.Install(services);
        services.AddSingleton<TimeProvider>(clock);
        services.AddSingleton(handled);
        services.AddActorContext();
        services.AddTenantContext();
        services.AddDbContext<ModuleDatabase>(options =>
            options.UseSqlite(connection).UseSqliteStrictTables()
        );
        services.AddSqliteInbox<ModuleDatabase>(Inbox);
        services.AddSqliteInboxProcessor<ModuleDatabase>(Inbox, TimeSpan.FromSeconds(30));
        services.AddInboxHandler<ModuleDatabase, ContextHandler>(Subscription);
        services.AddEfInboxTransactionSource<ModuleDatabase>();
        services.AddInboxWorker<ModuleDatabase>(
            Subscription,
            new() { IdleDelay = Idle, FailureDelay = Failure },
            batchSize: 10
        );
        await using var provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
        );
        await ReceiveAsync(provider, "alpha", "beta", "alpha");

        var worker = provider.GetRequiredService<IHostedService>();
        await worker.StartAsync(Token);
        var pause = await clock
            .TimerStartedAsync([Idle, Failure], Token)
            .WaitAsync(TimeSpan.FromSeconds(30), Token);
        await worker.StopAsync(Token).WaitAsync(TimeSpan.FromSeconds(10), Token);

        Assert.Empty(logs.Alerts());
        Assert.Equal(Idle, pause);
        Assert.Equal(["alpha", "beta", "alpha"], handled.Select(call => call.Tenant.Value));
        Assert.Equal(3, handled.Select(call => call.Actor.Initiator).Distinct().Count());
        Assert.Single(handled.Select(call => call.Transaction).Distinct());
    }

    private static async Task ReceiveAsync(ServiceProvider provider, params string[] tenants)
    {
        await using var scope = provider.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<ModuleDatabase>();
        var inbox = scope.ServiceProvider.GetRequiredService<IInbox<ModuleDatabase>>();
        await database.Database.EnsureCreatedAsync(Token);
        foreach (string tenant in tenants)
        {
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            await inbox.ReceiveAsync(
                transaction.GetDbTransaction(),
                Subscription,
                new(Guid.NewGuid(), "orders", "placed", 1, JsonElement.Parse("{}"), tenant),
                Token
            );
            await transaction.CommitAsync(Token);
        }
    }

    private sealed class ModuleDatabase(DbContextOptions<ModuleDatabase> options)
        : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.ConfigureSqliteInboxTable(Inbox);
    }

    private sealed class ContextHandler(
        ModuleDatabase database,
        ITenantContextInitializer tenants,
        ITenantContextAccessor tenant,
        IActorContextInitializer actors,
        IActorContextAccessor actor,
        ConcurrentQueue<HandledDelivery> handled
    ) : EfInboxHandler<ModuleDatabase>(database)
    {
        protected override Task HandleAsync(
            IncomingMessage message,
            DbTransaction transaction,
            CancellationToken cancellationToken
        )
        {
            tenants.Initialize(TenantContext.ForTenant(new(message.TenantKey!)));
            actors.Initialize(
                new(
                    Actor.System(new ActorId("notes-worker")),
                    Actor.Human(new ActorId($"user-{message.MessageId}"))
                )
            );
            handled.Enqueue(new(tenant.Current.RequireTenant(), actor.Current, transaction));
            return Task.CompletedTask;
        }
    }
}
