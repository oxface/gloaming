using System.Data.Common;
using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Messaging.Hosting;
using Gloaming.Messaging.TestSupport;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using SQLitePCL;

namespace Gloaming.Messaging.Sqlite.Tests;

// The EF inbox transaction source when the caller cancels. It begins with BEGIN IMMEDIATE, so on
// SQLite it waits for the write lock, and the driver doesn't end that wait.
public sealed class EfInboxTransactionCancellationTests : IAsyncLifetime
{
    private const string Subscription = "billing";

    private readonly string _connection = new SqliteConnectionStringBuilder(
        SqliteBilling.NewDatabase()
    )
    {
        DefaultTimeout = 1,
    }.ConnectionString;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await using var setup = new SqliteConnection(_connection);
        await setup.OpenAsync(Token);
        await using var command = setup.CreateCommand();
        command.CommandText = SqliteBilling.Ddl;
        await command.ExecuteNonQueryAsync(Token);
    }

    public ValueTask DisposeAsync()
    {
        SqliteBilling.DeleteDatabase(_connection);
        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task InboxWorker_StoppedWhileItWaitsForTheWriteLock_EndsWithoutAnError()
    {
        BackgroundService? worker = null;
        Task? stopped = null;
        var begin = new BeginObserver(() => stopped ??= worker!.StopAsync(Token));
        var logs = new RecordingLogs();
        var services = new ServiceCollection();
        logs.Install(services);
        services
            .AddDbContext<Billing>(options => options.UseSqlite(_connection).AddInterceptors(begin))
            .AddSqliteInboxProcessor<Billing>(SqliteBilling.Inbox, TimeSpan.Zero)
            .AddInboxHandler<Billing, UnusedHandler>(Subscription)
            .AddEfInboxTransactionSource<Billing>()
            .AddInboxWorker<Billing>(
                Subscription,
                new() { IdleDelay = TimeSpan.FromHours(1), FailureDelay = TimeSpan.FromHours(1) }
            );
        await using var provider = services.BuildServiceProvider();
        worker = Assert.IsAssignableFrom<BackgroundService>(
            Assert.Single(provider.GetServices<IHostedService>())
        );
        await using var writer = new SqliteConnection(_connection);
        await writer.OpenAsync(Token);
        await using var held = await writer.BeginTransactionAsync(Token);

        await worker.StartAsync(Token);
        await worker.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(30), Token);

        Assert.NotNull(stopped);
        await stopped;
        Assert.Empty(logs.Alerts());
    }

    [Fact]
    public async Task TransactionSource_CancelledWhileItWaitsForTheWriteLock_ThrowsTheCallersCancellation()
    {
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);
        await using var database = Context(new BeginObserver(caller.Cancel));
        await using var writer = new SqliteConnection(_connection);
        await writer.OpenAsync(Token);
        await using var held = await writer.BeginTransactionAsync(Token);

        var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new EfInboxTransactionSource<Billing>(database).BeginAsync(caller.Token)
        );

        Assert.Equal(caller.Token, cancelled.CancellationToken);
        Assert.IsType<SqliteException>(cancelled.InnerException);
    }

    [Fact]
    public async Task TransactionSource_WithACancelledTokenOnAnOpenConnection_IsRejected()
    {
        await using var database = Context();
        await database.Database.OpenConnectionAsync(Token);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new EfInboxTransactionSource<Billing>(database).BeginAsync(new(canceled: true))
        );
    }

    private Billing Context(params IInterceptor[] interceptors) =>
        new(
            new DbContextOptionsBuilder<Billing>()
                .UseSqlite(_connection)
                .AddInterceptors(interceptors)
                .Options
        );

    public sealed class Billing(DbContextOptions<Billing> options) : DbContext(options);

    private sealed class UnusedHandler : IInboxHandler<Billing>
    {
        public Task HandleAsync(InboxDelivery delivery, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    // Calls back while the BEGIN is compiled: after the driver looked at the token, and before the
    // wait for the lock.
    private sealed class BeginObserver(Action onBegin) : DbConnectionInterceptor
    {
        public override Task ConnectionOpenedAsync(
            DbConnection connection,
            ConnectionEndEventData eventData,
            CancellationToken cancellationToken = default
        )
        {
            raw.sqlite3_set_authorizer(
                ((SqliteConnection)connection).Handle,
                (object _, int action, utf8z _, utf8z _, utf8z _, utf8z _) =>
                {
                    if (action == raw.SQLITE_TRANSACTION)
                        onBegin();
                    return raw.SQLITE_OK;
                },
                null!
            );
            return Task.CompletedTask;
        }
    }
}
