using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Tests.Infrastructure;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Messaging.SqlServer.IntegrationTests;

// The EF adapter's inbox handler on SQL Server: the Hosting step body begins the transaction
// through the context, and the handler's tracked changes save in it with the processed delivery.
public sealed class EfAdapterTests(SqlServerFixture sqlServer)
{
    private const string Subscription = "billing";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TrackedChanges_OfAnEfHandler_CommitWithTheProcessedDelivery()
    {
        var (connection, reads) = await SqlServerBilling.CreateAsync(sqlServer, true, Token);
        await using var _ = reads;
        var message = await ReceiveAsync(reads);
        await using var services = Services(connection);
        await using var scope = services.CreateAsyncScope();
        var handler = new InvoiceHandler(scope.ServiceProvider.GetRequiredService<Invoicing>());
        var processor = new SqlServerInboxProcessor<Invoicing>(
            SqlServerBilling.Inbox,
            new(TimeSpan.Zero)
        );

        await using var transaction = await new EfInboxTransactionSource<Invoicing>(
            scope.ServiceProvider.GetRequiredService<Invoicing>()
        ).BeginAsync(Token);
        var result = await processor.ProcessNextAsync(
            transaction.Transaction,
            Subscription,
            handler,
            Token
        );
        await transaction.CommitAsync();

        Assert.Equal(InboxProcessingResult.Processed, result);
        Assert.Equal(1, await CountAsync(reads, $"billing.invoices WHERE id = '{message}'"));
        Assert.Equal(1, await CountAsync(reads, "billing.inbox WHERE processed_at IS NOT NULL"));
    }

    [Fact]
    public async Task Delivery_OnAnotherTransactionThanTheContexts_IsRejectedBeforeTheHandlerRuns()
    {
        var (connection, reads) = await SqlServerBilling.CreateAsync(sqlServer, true, Token);
        await using var _ = reads;
        await using var services = Services(connection);
        await using var scope = services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<Invoicing>();
        var handler = new InvoiceHandler(database);
        await using var context = await database.Database.BeginTransactionAsync(Token);
        await using var other = new SqlConnection(connection);
        await other.OpenAsync(Token);
        await using var transaction = await other.BeginTransactionAsync(Token);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            handler.HandleAsync(new InboxDelivery(Incoming(), transaction), Token)
        );

        Assert.Equal(0, handler.Calls);
    }

    // Such a save would commit on its own, again on every retry of the refused delivery.
    [Fact]
    public async Task HandlersOwnSave_OnAContextWithoutATransaction_IsNotStored()
    {
        var (connection, reads) = await SqlServerBilling.CreateAsync(sqlServer, true, Token);
        await using var _ = reads;
        await using var services = Services(connection);
        await using var scope = services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<Invoicing>();
        var handler = new InvoiceHandler(database)
        {
            AfterStaging = _ => database.SaveChangesAsync(Token),
        };
        await using var other = new SqlConnection(connection);
        await other.OpenAsync(Token);
        await using var transaction = await other.BeginTransactionAsync(Token);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            handler.HandleAsync(new InboxDelivery(Incoming(), transaction), Token)
        );

        Assert.Equal(0, await CountAsync(reads, "billing.invoices"));
    }

    // With MultipleActiveResultSets, EF sets no savepoint around its save, so a save after the
    // native transaction ended would run in autocommit, again on every retry.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TrackedChanges_WhenTheHandlerEndedTheNativeTransaction_AreNotSaved(
        bool commits
    )
    {
        var (connection, reads) = await SqlServerBilling.CreateAsync(sqlServer, true, Token);
        await using var _ = reads;
        await ReceiveAsync(reads);
        var multipleResultSets = new SqlConnectionStringBuilder(connection)
        {
            MultipleActiveResultSets = true,
        };
        await using var services = Services(multipleResultSets.ConnectionString);
        await using var scope = services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<Invoicing>();
        var handler = new InvoiceHandler(database)
        {
            AfterStaging = native =>
                commits ? native.CommitAsync(Token) : native.RollbackAsync(Token),
        };
        var processor = new SqlServerInboxProcessor<Invoicing>(
            SqlServerBilling.Inbox,
            new(TimeSpan.Zero)
        );

        await using (
            var transaction = await new EfInboxTransactionSource<Invoicing>(database).BeginAsync(
                Token
            )
        )
        {
            var failure = await Assert.ThrowsAsync<InboxFailureAccountingException>(() =>
                processor.ProcessNextAsync(transaction.Transaction, Subscription, handler, Token)
            );
            Assert.IsType<InvalidOperationException>(failure.ProcessingFailure);
        }

        Assert.Equal(0, await CountAsync(reads, "billing.invoices"));
        Assert.Equal(
            1,
            await CountAsync(
                reads,
                "billing.inbox WHERE processed_at IS NULL AND failure_count = 0"
            )
        );
    }

    private static async Task<Guid> ReceiveAsync(SqlConnection reads)
    {
        var message = Incoming();
        await using var transaction = (SqlTransaction)await reads.BeginTransactionAsync(Token);
        Assert.Equal(
            InboxReceiveResult.Queued,
            await new SqlServerInbox<Invoicing>(SqlServerBilling.Inbox).ReceiveAsync(
                transaction,
                Subscription,
                message,
                Token
            )
        );
        await transaction.CommitAsync(Token);
        return message.MessageId;
    }

    private static IncomingMessage Incoming() =>
        new(
            Guid.NewGuid(),
            "orders",
            "orders.placed",
            1,
            System.Text.Json.JsonSerializer.SerializeToElement(new { amount = 7 }),
            "tenant-alpha"
        );

    private static ServiceProvider Services(string connection) =>
        new ServiceCollection()
            .AddDbContext<Invoicing>(options => options.UseSqlServer(connection))
            .BuildServiceProvider();

    private static async Task<int> CountAsync(SqlConnection reads, string from)
    {
        await using var command = new SqlCommand($"SELECT COUNT(*) FROM {from}", reads);
        return (int)(await command.ExecuteScalarAsync(Token))!;
    }

    public sealed class Invoice
    {
        public Guid Id { get; set; }
    }

    // The processing context and store key; it maps the module's invoices, not the inbox.
    public sealed class Invoicing(DbContextOptions<Invoicing> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.Entity<Invoice>().ToTable("invoices", "billing");
    }

    private sealed class InvoiceHandler(Invoicing database) : EfInboxHandler<Invoicing>(database)
    {
        public int Calls { get; private set; }

        public Func<System.Data.Common.DbTransaction, Task>? AfterStaging { get; init; }

        protected override Task HandleAsync(
            IncomingMessage message,
            System.Data.Common.DbTransaction transaction,
            CancellationToken cancellationToken
        )
        {
            Calls++;
            Database.Add(new Invoice { Id = message.MessageId });
            return AfterStaging?.Invoke(transaction) ?? Task.CompletedTask;
        }
    }
}
