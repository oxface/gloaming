using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Messaging.Hosting;
using Gloaming.Messaging.TestSupport;
using Gloaming.Tests.Infrastructure;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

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
        var logs = new RecordingLogs();
        var services = new ServiceCollection();
        logs.Install(services);
        await using var session = new SqliteConnection(_connection);
        services
            .AddDbContext<Billing>(options => options.UseSqlite(session))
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
        using var stop = new CancellationTokenSource();
        await using var stopping = stop.Token.Register(() => stopped = worker.StopAsync(Token));

        await SqliteLockWait.CancelOnceItWaitsAsync(
            session,
            async () =>
            {
                await worker.StartAsync(Token);
                await worker.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(30), Token);
            },
            stop
        );

        Assert.NotNull(stopped);
        await stopped;
        Assert.Empty(logs.Alerts());
    }

    [Fact]
    public async Task TransactionSource_CancelledWhileItWaitsForTheWriteLock_ThrowsTheCallersCancellation()
    {
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);
        await using var database = Context();
        await using var writer = new SqliteConnection(_connection);
        await writer.OpenAsync(Token);
        await using var held = await writer.BeginTransactionAsync(Token);

        var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            SqliteLockWait.CancelOnceItWaitsAsync(
                (SqliteConnection)database.Database.GetDbConnection(),
                () => new EfInboxTransactionSource<Billing>(database).BeginAsync(caller.Token),
                caller
            )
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

    private Billing Context() =>
        new(new DbContextOptionsBuilder<Billing>().UseSqlite(_connection).Options);

    public sealed class Billing(DbContextOptions<Billing> options) : DbContext(options);

    private sealed class UnusedHandler : IInboxHandler<Billing>
    {
        public Task HandleAsync(InboxDelivery delivery, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}
