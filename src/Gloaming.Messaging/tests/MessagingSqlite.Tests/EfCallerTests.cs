using System.Data.Common;
using System.Text.Json;
using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Messaging.StorageBehaviour;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Messaging.Sqlite.Tests;

// What an EF caller asks of the adapter where the database decides nothing about the outcome: the
// connections and transactions that it hands to the stores.
public sealed class EfCallerTests : IAsyncLifetime
{
    private const string Subscription = "billing";

    private readonly string _connection = SqliteBilling.NewDatabase();
    private readonly ServiceProvider _services;

    public EfCallerTests() =>
        _services = new ServiceCollection()
            .AddDbContext<InvoiceContext>(options => options.UseSqlite(_connection))
            .BuildServiceProvider();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await using var setup = new SqliteConnection(_connection);
        await setup.OpenAsync(Token);
        await using var command = setup.CreateCommand();
        command.CommandText = SqliteBilling.Ddl;
        await command.ExecuteNonQueryAsync(Token);
    }

    public async ValueTask DisposeAsync()
    {
        await _services.DisposeAsync();
        SqliteBilling.DeleteDatabase(_connection);
    }

    // The context's own transaction keeps its connection open, which the source refuses.
    [Fact]
    public async Task TransactionSource_OnAContextWithATransaction_ThrowsAndKeepsTheCallersTransaction()
    {
        await using var scope = _services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<InvoiceContext>();
        await using var transaction = await database.Database.BeginTransactionAsync(Token);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new EfInboxTransactionSource<InvoiceContext>(database).BeginAsync(Token)
        );

        Assert.Same(transaction, database.Database.CurrentTransaction);
    }

    // Dispatchers of two contexts can run at once only on two connections.
    [Fact]
    public async Task DispatchConnections_OfTwoContexts_AreEachContextsOwn()
    {
        await using var first = _services.CreateAsyncScope();
        await using var second = _services.CreateAsyncScope();
        var database = first.ServiceProvider.GetRequiredService<InvoiceContext>();
        var other = second.ServiceProvider.GetRequiredService<InvoiceContext>();

        var connection = await database.OpenDispatchConnectionAsync(Token);
        var otherConnection = await other.OpenDispatchConnectionAsync(Token);

        Assert.Same(database.Database.GetDbConnection(), connection);
        Assert.Same(other.Database.GetDbConnection(), otherConnection);
        Assert.NotSame(connection, otherConnection);
    }

    // The dispatcher begins its own transactions, so it takes a connection nobody else has in use.
    // Opened without a transaction, only the connection's state tells that somebody has it open.
    [Fact]
    public async Task DispatchConnection_OnAContextWhoseConnectionIsOpen_IsRefused()
    {
        await using var scope = _services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<InvoiceContext>();
        await database.Database.OpenConnectionAsync(Token);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            database.OpenDispatchConnectionAsync(Token)
        );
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
            new SqliteConnectionStringBuilder(_connection) { DefaultTimeout = 77 }.ConnectionString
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
        await using var reads = new SqliteConnection(_connection);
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
}
