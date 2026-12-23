using System.Data.Common;
using System.Text.Json;
using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Messaging.Sqlite;
using Gloaming.Messaging.StorageBehaviour;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Messaging.EntityFrameworkCoreSqlite.Tests;

// An EF caller on SQLite: tracked business changes saved by EF commit and roll back with the
// message and the delivery, in a transaction begun through the context.
public sealed class EfCallerTests : IAsyncLifetime
{
    private const string Subscription = "billing";

    private readonly string connection = SqliteBilling.NewDatabase();
    private readonly ServiceProvider services;

    public EfCallerTests() =>
        services = new ServiceCollection()
            .AddDbContext<InvoiceContext>(options => options.UseSqlite(connection))
            .BuildServiceProvider();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await using var setup = new SqliteConnection(connection);
        await setup.OpenAsync(Token);
        await using var command = setup.CreateCommand();
        command.CommandText = SqliteBilling.Ddl;
        await command.ExecuteNonQueryAsync(Token);
    }

    public async ValueTask DisposeAsync()
    {
        await services.DisposeAsync();
        SqliteBilling.DeleteDatabase(connection);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BusinessChangeAndOutboxMessage_OnCommitOrRollback_FollowTheCallerTransaction(
        bool commit
    )
    {
        var outbox = new SqliteOutbox<InvoiceContext>(SqliteBilling.Outbox);
        await using (var scope = services.CreateAsyncScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<InvoiceContext>();
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            var id = Guid.NewGuid();
            database.Invoices.Add(new Invoice { Id = id });
            await database.SaveChangesAsync(Token);
            await outbox.EnqueueAsync(
                transaction.GetDbTransaction(),
                new OutgoingMessage(id, "billing.invoiced", "billing.invoiced", 1, Amount()),
                Token
            );
            if (commit)
                await transaction.CommitAsync(Token);
            else
                await transaction.RollbackAsync(Token);
        }

        long expected = commit ? 1 : 0;
        Assert.Equal(expected, await CountAsync("\"invoices\""));
        Assert.Equal(expected, await CountAsync("\"main\".\"billing\"\"outbox\""));
    }

    // The worker body begins the step's transaction through the scoped context; the EF handler
    // checks the delivery carries that transaction and saves its tracked change in it. A failed
    // handler's save is undone with the savepoint and the failure is recorded instead.
    [Fact]
    public async Task EfInboxHandlerSave_InAProcessingStep_IsKeptOnlyWhenTheHandlerSucceeds()
    {
        var incoming = new IncomingMessage(Guid.NewGuid(), "orders", "orders.placed", 1, Amount());
        await using (var scope = services.CreateAsyncScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<InvoiceContext>();
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            Assert.Equal(
                InboxReceiveResult.Queued,
                await new SqliteInbox<InvoiceContext>(SqliteBilling.Inbox).ReceiveAsync(
                    transaction.GetDbTransaction(),
                    Subscription,
                    incoming,
                    Token
                )
            );
            await transaction.CommitAsync(Token);
        }

        var processor = new SqliteInboxProcessor<InvoiceContext>(
            SqliteBilling.Inbox,
            new(TimeSpan.Zero)
        );
        Assert.Equal(InboxProcessingResult.FailureRecorded, await StepAsync(failAfterSave: true));
        Assert.Equal(0L, await CountAsync("\"invoices\""));
        Assert.Equal(InboxProcessingResult.Processed, await StepAsync(failAfterSave: false));
        Assert.Equal(InboxProcessingResult.NoWork, await StepAsync(failAfterSave: false));
        Assert.Equal(1L, await CountAsync("\"invoices\""));
        Assert.Equal(
            1L,
            await CountAsync(
                "\"main\".\"billing_inbox\"",
                "processed_at IS NOT NULL AND failure_count = 1"
            )
        );

        async Task<InboxProcessingResult> StepAsync(bool failAfterSave)
        {
            await using var scope = services.CreateAsyncScope();
            var database = scope.ServiceProvider.GetRequiredService<InvoiceContext>();
            await using var transaction = await new EfInboxTransactionSource<InvoiceContext>(
                database
            ).BeginAsync(Token);
            var result = await processor.ProcessNextAsync(
                transaction.Transaction,
                Subscription,
                new InvoiceHandler(database, failAfterSave),
                Token
            );
            await transaction.CommitAsync();
            return result;
        }
    }

    // EF refuses the second transaction, so the source needs no check of its own.
    [Fact]
    public async Task TransactionSource_OnAContextWithATransaction_ThrowsAndKeepsTheCallersTransaction()
    {
        await using var scope = services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<InvoiceContext>();
        await using var transaction = await database.Database.BeginTransactionAsync(Token);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new EfInboxTransactionSource<InvoiceContext>(database).BeginAsync(Token)
        );

        Assert.Same(transaction, database.Database.CurrentTransaction);
    }

    // EF begins the transaction on the connection it was given, and the store's command runs on
    // that connection under its default timeout.
    [Theory]
    [InlineData(5, 5)]
    [InlineData(null, 77)]
    public async Task OutboxCommand_OnAConnectionEfUses_HasEfsConfiguredTimeoutOrElseTheConnectionStrings(
        int? configured,
        int expected
    )
    {
        await using var session = new RecordingConnection(
            new SqliteConnectionStringBuilder(connection) { DefaultTimeout = 77 }.ConnectionString
        );
        await using var database = new InvoiceContext(
            new DbContextOptionsBuilder<InvoiceContext>()
                .UseSqlite(session, ef => ef.CommandTimeout(configured))
                .Options
        );
        await using var transaction = await database.Database.BeginTransactionAsync(Token);

        await new SqliteOutbox<InvoiceContext>(SqliteBilling.Outbox).EnqueueAsync(
            transaction.GetDbTransaction(),
            new OutgoingMessage(
                Guid.NewGuid(),
                "billing.invoiced",
                "billing.invoiced",
                1,
                Amount()
            ),
            Token
        );

        var enqueue = Assert.Single(session.Commands, x => x.CommandText.Contains("\"main\"."));
        Assert.Equal(expected, enqueue.CommandTimeout);
    }

    private static JsonElement Amount() => JsonSerializer.SerializeToElement(new { amount = 7 });

    // Only this file's fixed table names and predicates are concatenated.
    private async Task<long> CountAsync(string table, string? where = null)
    {
        await using var reads = new SqliteConnection(connection);
        await reads.OpenAsync(Token);
        await using var command = reads.CreateCommand();
        command.CommandText =
            "SELECT count(*) FROM " + table + (where is null ? "" : " WHERE " + where);
        return (long)(await command.ExecuteScalarAsync(Token))!;
    }

    // Keeps every command the connection creates.
    private sealed class RecordingConnection(string connectionString)
        : SqliteConnection(connectionString)
    {
        internal List<SqliteCommand> Commands { get; } = [];

        public override SqliteCommand CreateCommand()
        {
            var command = base.CreateCommand();
            Commands.Add(command);
            return command;
        }
    }

    public sealed class Invoice
    {
        public Guid Id { get; set; }
    }

    public sealed class InvoiceContext(DbContextOptions<InvoiceContext> options)
        : DbContext(options)
    {
        public DbSet<Invoice> Invoices => Set<Invoice>();

        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder
                .Entity<Invoice>()
                .ToTable("invoices")
                .Property(row => row.Id)
                .HasColumnName("id");
    }

    // Saves through the base class; a failing handler saves first, then throws, so the
    // savepoint rollback must undo a write EF already sent.
    private sealed class InvoiceHandler(InvoiceContext database, bool failAfterSave)
        : EfInboxHandler<InvoiceContext>(database)
    {
        protected override async Task HandleAsync(
            IncomingMessage message,
            DbTransaction transaction,
            CancellationToken cancellationToken
        )
        {
            Database.Invoices.Add(new Invoice { Id = message.MessageId });
            if (!failAfterSave)
                return;

            await Database.SaveChangesAsync(cancellationToken);
            throw new InvalidOperationException("The invoice could not be issued.");
        }
    }
}
