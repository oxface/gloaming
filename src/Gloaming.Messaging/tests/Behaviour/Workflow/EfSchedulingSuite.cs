using System.Data.Common;
using System.Text.Json;
using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Messaging.Hosting;
using Gloaming.Messaging.TestSupport;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Gloaming.Messaging.WorkflowBehaviour;

// What the EF classes of due and recurring work have in common: a module's context with its own
// rows, and a save beside the stores in one transaction of that context.
public abstract class EfSchedulingSuite(TestDatabase provider)
{
    protected const string Scope = "billing";
    protected static readonly DateTimeOffset Due = new(2030, 3, 15, 9, 0, 0, TimeSpan.Zero);

    // How long a test waits for its workers: longer than one of them waits for the write lock.
    protected static readonly TimeSpan Patience = TimeSpan.FromSeconds(180);

    protected static CancellationToken Token => TestContext.Current.CancellationToken;

    // The DDL text of the tables that the stores use.
    protected abstract string SchedulingTablesSql { get; }

    // Fails while a note of the same ID exists, after the write.
    protected async Task SaveAsync(string connection, Guid note, Func<DbTransaction, Task> write)
    {
        await using var database = Context(connection);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        await write(transaction.GetDbTransaction());
        database.Add(new Note(note));
        await database.SaveChangesAsync(Token);
        await transaction.CommitAsync(Token);
    }

    protected async Task SaveFailsAsync(
        string connection,
        Guid existing,
        Func<DbTransaction, Task> write
    )
    {
        var failure = await Assert.ThrowsAsync<DbUpdateException>(() =>
            SaveAsync(connection, existing, write)
        );
        Assert.True(provider.IsUniqueViolation((DbException)failure.InnerException!));
    }

    // Runs a worker over a context with a retrying strategy until it waits, and expects that to be the
    // pause after a round that left no work, without a failure. The host's clock stands at Due, unless the
    // test gives the instant.
    protected async Task RunOverRetriesAsync(
        string connection,
        Action<IServiceCollection, WorkerPollingOptions> addWorker,
        DateTimeOffset? now = null
    )
    {
        var polling = new WorkerPollingOptions
        {
            IdleDelay = TimeSpan.FromMinutes(1),
            FailureDelay = TimeSpan.FromMinutes(5),
        };
        var clock = new TimerSignallingTimeProvider();
        clock.SetUtcNow(now ?? Due);
        using var logs = new RecordingLogs();
        var services = new ServiceCollection();
        logs.Install(services);
        services.AddSingleton<TimeProvider>(clock);
        services.AddDbContext<WorkflowDatabase>(options =>
            provider.UseRetries(options, connection, maxRetryCount: 3)
        );
        services.AddEfInboxTransactionSource<WorkflowDatabase>();
        addWorker(services, polling);
        await using var host = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
        );
        var worker = host.GetRequiredService<IHostedService>();

        await worker.StartAsync(Token);
        try
        {
            Assert.Equal(
                polling.IdleDelay,
                await clock
                    .TimerStartedAsync([polling.IdleDelay, polling.FailureDelay], Token)
                    .WaitAsync(TimeSpan.FromSeconds(30), Token)
            );
        }
        finally
        {
            await worker.StopAsync(Token).WaitAsync(TimeSpan.FromSeconds(10), Token);
        }

        Assert.Empty(logs.Alerts());
    }

    protected Task<int> CountAsync(WorkflowDatabase database, StorageTable table)
    {
        string sql =
            "SELECT CAST(COUNT(*) AS int) AS \"Value\" FROM "
            + provider.Table(table.Schema, table.Name);
        return database.Database.SqlQueryRaw<int>(sql).SingleAsync(Token);
    }

    // Workers that write in a loop can starve one another on a database that queues no writers, so
    // none of them gives up within a test.
    protected async Task<string> DatabaseAsync()
    {
        string connection = provider.WithWriterWait(await provider.CreateDatabaseAsync(Token), 120);
        await using (var database = Context(connection))
            await database.Database.EnsureCreatedAsync(Token);

        await using var tables = provider.Connect(connection);
        await tables.OpenAsync(Token);
        await using var command = tables.CreateCommand();
        command.CommandText = SchedulingTablesSql;
        await command.ExecuteNonQueryAsync(Token);
        return connection;
    }

    protected DbContextOptionsBuilder Use(DbContextOptionsBuilder options, string connection) =>
        provider.Use(options, connection);

    protected WorkflowDatabase Context(string connection) =>
        new(provider.Use(new DbContextOptionsBuilder<WorkflowDatabase>(), connection).Options);

    protected static DueIntentKey Key() => new(Scope, Guid.NewGuid(), Guid.NewGuid());

    protected static OutgoingMessage Reminder(Guid id) =>
        new(id, "billing.route", "billing.reminder", 1, JsonElement.Parse("{}"));
}
