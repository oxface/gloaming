using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Tests.Infrastructure;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Messaging.SqlServer.IntegrationTests;

// The EF adapter's inbox handler with a delivery whose transaction is not the context's. What it
// saves with its own delivery is in EfInboxHandlerBehaviour.
public sealed class EfAdapterTests(SqlServerFixture sqlServer)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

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
