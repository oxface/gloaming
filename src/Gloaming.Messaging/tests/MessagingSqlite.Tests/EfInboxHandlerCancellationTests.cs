using System.Data.Common;
using System.Text.Json;
using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Messaging.StorageBehaviour;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;

namespace Gloaming.Messaging.Sqlite.Tests;

// What the caller of an EF inbox handler receives when its override, or the save after it, fails: a
// caller of its own, and the processing step. The save is virtual too, so it can also throw before
// it returns its task.
public sealed class EfInboxHandlerCancellationTests : IAsyncLifetime
{
    private const string Subscription = "billing";

    private readonly string _connection = SqliteBilling.NewDatabase();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public static TheoryData<string> Places { get; } =
        new("handler", "handler before its task", "save", "save before its task");

    public static TheoryData<string> OwnCode { get; } = new("handler", "handler before its task");

    public static TheoryData<string> Saves { get; } = new("save", "save before its task");

    public static TheoryData<string, string> PlacesAndShapes { get; } =
        new MatrixTheoryData<string, string>(
            ["handler", "handler before its task", "save", "save before its task"],
            ["driver", "save", "query", "another token"]
        );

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

    [Theory]
    [MemberData(nameof(PlacesAndShapes))]
    public async Task Handler_ReportingTheCancellationItsOwnWay_ThrowsTheCallersCancellation(
        string place,
        string shape
    )
    {
        var failure = CancelledStatement.Create(shape);

        var (caller, thrown) = await HandleAsync(place, failure, cancel: true);

        var cancelled = Assert.IsType<OperationCanceledException>(thrown);
        Assert.Equal(caller, cancelled.CancellationToken);
        Assert.Same(failure, cancelled.InnerException);
    }

    [Theory]
    [MemberData(nameof(OwnCode))]
    public async Task Handler_RefusingAfterTheCallerCancelled_ThrowsTheRefusal(string place)
    {
        var refusal = new InvalidOperationException("refused by the consumer");

        var (_, thrown) = await HandleAsync(place, refusal, cancel: true);

        Assert.Same(refusal, thrown);
    }

    // A save guard's refusal looks like SqlClient's report of a cancelled command.
    [Theory]
    [MemberData(nameof(Saves))]
    public async Task Save_RefusedAfterTheCallerCancelled_ThrowsTheCallersCancellation(string place)
    {
        var refusal = new InvalidOperationException("refused by the consumer");

        var (caller, thrown) = await HandleAsync(place, refusal, cancel: true);

        var cancelled = Assert.IsType<OperationCanceledException>(thrown);
        Assert.Equal(caller, cancelled.CancellationToken);
        Assert.Same(refusal, cancelled.InnerException);
    }

    [Theory]
    [MemberData(nameof(Places))]
    public async Task Handler_FailingWithoutCancellation_ThrowsThatFailure(string place)
    {
        var failure = CancelledStatement.Create("driver");

        var (_, thrown) = await HandleAsync(place, failure, cancel: false);

        Assert.Same(failure, thrown);
    }

    // SqlClient can report a cancelled command as an InvalidOperationException, without a
    // DbException. In an open transaction EF creates a savepoint before the save's command, and it
    // puts its own exception around what the command throws, but not around the savepoint's
    // failure.
    [Theory]
    [InlineData("savepoint", true)]
    [InlineData("savepoint", false)]
    [InlineData("command", true)]
    [InlineData("command", false)]
    public async Task Save_WhoseStatementFailsWithoutADatabaseError_ThrowsTheCancellationIfTheCallerCancelled(
        string statement,
        bool cancel
    )
    {
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var failure = new InvalidOperationException("Operation cancelled by user.");
        var failing = new Failing(statement, cancel ? caller : null, failure);
        await using var database = new Invoices(
            new DbContextOptionsBuilder<Invoices>()
                .UseSqlite(_connection)
                .AddInterceptors(new FailingSavepoint(failing), new FailingCommand(failing))
                .Options
        );
        await using var transaction = await database.Database.BeginTransactionAsync(Token);

        var thrown = await Record.ExceptionAsync(() =>
            new Invoicing(database).HandleAsync(
                new InboxDelivery(Incoming(), transaction.GetDbTransaction()),
                caller.Token
            )
        );

        if (cancel)
        {
            var cancelled = Assert.IsType<OperationCanceledException>(thrown);
            Assert.Equal(caller.Token, cancelled.CancellationToken);
            thrown = cancelled.InnerException;
        }

        Assert.Same(
            failure,
            statement == "command"
                ? Assert.IsType<DbUpdateException>(thrown).InnerException
                : thrown
        );
    }

    [Theory]
    [InlineData("handler", true)]
    [InlineData("handler before its task", true)]
    [InlineData("handler", false)]
    [InlineData("save", false)]
    [InlineData("save before its task", false)]
    public async Task ProcessingStep_WhoseEfHandlerRefuses_RecordsTheFailure(
        string place,
        bool cancel
    )
    {
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);
        await ReceiveAsync();

        var result = await ProcessAsync(place, cancel ? caller : null, caller.Token);

        Assert.Equal(new InboxProcessingResult(0, 1), result);
        Assert.Equal(1L, await FailuresAsync());
    }

    // The refusal is inside the cancellation, so this step records nothing and the next one does.
    [Theory]
    [MemberData(nameof(Saves))]
    public async Task ProcessingStep_WhoseSaveIsRefusedAfterTheCallerCancelled_LeavesTheDeliveryToTheNextStep(
        string place
    )
    {
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);
        await ReceiveAsync();

        var cancelled = await Assert.ThrowsAsync<OperationCanceledException>(() =>
            ProcessAsync(place, caller, caller.Token)
        );

        Assert.Equal(caller.Token, cancelled.CancellationToken);
        Assert.IsType<InvalidOperationException>(cancelled.InnerException);
        Assert.Equal(0L, await FailuresAsync());
        Assert.Equal(
            new InboxProcessingResult(0, 1),
            await ProcessAsync(place, cancelling: null, Token)
        );
        Assert.Equal(1L, await FailuresAsync());
    }

    private async Task ReceiveAsync()
    {
        await using var connection = new SqliteConnection(_connection);
        await connection.OpenAsync(Token);
        await using var transaction = await connection.BeginTransactionAsync(Token);
        await new SqliteInbox<Billing>(SqliteBilling.Inbox).ReceiveAsync(
            transaction,
            Subscription,
            Incoming(),
            Token
        );
        await transaction.CommitAsync(Token);
    }

    // One step with a context and a transaction of its own, whose handler refuses at the place.
    private async Task<InboxProcessingResult> ProcessAsync(
        string place,
        CancellationTokenSource? cancelling,
        CancellationToken caller
    )
    {
        var failing = new Failing(
            place,
            cancelling,
            new InvalidOperationException("refused by the consumer")
        );
        await using var database = Context(failing);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        var result = await new SqliteInboxProcessor<Billing>(
            SqliteBilling.Inbox,
            TimeSpan.Zero
        ).ProcessAsync(
            transaction.GetDbTransaction(),
            Subscription,
            new Handler(database, failing),
            batchSize: 1,
            caller
        );
        await transaction.CommitAsync(Token);
        return result;
    }

    private async Task<object?> FailuresAsync()
    {
        await using var connection = new SqliteConnection(_connection);
        await connection.OpenAsync(Token);
        await using var reads = connection.CreateCommand();
        reads.CommandText = "SELECT failure_count FROM \"main\".\"billing_inbox\"";
        return await reads.ExecuteScalarAsync(Token);
    }

    private async Task<(CancellationToken Caller, Exception? Thrown)> HandleAsync(
        string place,
        Exception failure,
        bool cancel
    )
    {
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var failing = new Failing(place, cancel ? caller : null, failure);
        await using var database = Context(failing);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);

        var thrown = await Record.ExceptionAsync(() =>
            new Handler(database, failing).HandleAsync(
                new InboxDelivery(Incoming(), transaction.GetDbTransaction()),
                caller.Token
            )
        );

        return (caller.Token, thrown);
    }

    private Billing Context(Failing failing) =>
        new(new DbContextOptionsBuilder<Billing>().UseSqlite(_connection).Options, failing);

    private static IncomingMessage Incoming() =>
        new(
            Guid.NewGuid(),
            "orders",
            "orders.placed",
            1,
            JsonSerializer.SerializeToElement(new { amount = 7 })
        );

    // The place that fails, once the caller has cancelled if a caller is given.
    private sealed class Failing(string place, CancellationTokenSource? caller, Exception failure)
    {
        public Task<int> RunAsync(string at)
        {
            if (place == at + " before its task")
            {
                caller?.Cancel();
                throw failure;
            }

            return place == at ? FailAsync() : Task.FromResult(0);
        }

        private async Task<int> FailAsync()
        {
            if (caller is not null)
                await caller.CancelAsync();
            throw failure;
        }
    }

    private sealed class Billing(DbContextOptions<Billing> options, Failing failing)
        : DbContext(options)
    {
        public override Task<int> SaveChangesAsync(CancellationToken cancellationToken = default) =>
            failing.RunAsync("save");
    }

    private sealed class Invoice
    {
        public Guid Id { get; init; }
    }

    private sealed class Invoices(DbContextOptions<Invoices> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.Entity<Invoice>();
    }

    private sealed class Invoicing(Invoices database) : EfInboxHandler<Invoices>(database)
    {
        protected override Task HandleAsync(
            IncomingMessage message,
            DbTransaction transaction,
            CancellationToken cancellationToken
        )
        {
            Database.Add(new Invoice { Id = Guid.NewGuid() });
            return Task.CompletedTask;
        }
    }

    // Both fail in the place of the driver.
    private sealed class FailingSavepoint(Failing failing) : DbTransactionInterceptor
    {
        public override async ValueTask<InterceptionResult> CreatingSavepointAsync(
            DbTransaction transaction,
            TransactionEventData eventData,
            InterceptionResult result,
            CancellationToken cancellationToken = default
        )
        {
            await failing.RunAsync("savepoint");
            return result;
        }
    }

    private sealed class FailingCommand(Failing failing) : DbCommandInterceptor
    {
        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            await failing.RunAsync("command");
            return result;
        }
    }

    private sealed class Handler(Billing database, Failing failing)
        : EfInboxHandler<Billing>(database)
    {
        protected override Task HandleAsync(
            IncomingMessage message,
            DbTransaction transaction,
            CancellationToken cancellationToken
        ) => failing.RunAsync("handler");
    }
}
