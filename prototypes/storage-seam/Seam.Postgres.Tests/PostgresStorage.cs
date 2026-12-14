using System.Data;
using System.Data.Common;
using Gloaming.Messaging;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Seam.Behaviour;
using Seam.Contracts;
using Seam.Postgres;
using Testcontainers.PostgreSql;
using Xunit;

[assembly: AssemblyFixture(typeof(Seam.Postgres.Tests.PostgresContainer))]

namespace Seam.Postgres.Tests;

/// <summary>The suite's one container.</summary>
public sealed class PostgresContainer : IAsyncLifetime
{
    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder("postgres:18.6").Build();

    public string ConnectionString => _container.GetConnectionString();

    public async ValueTask InitializeAsync() => await _container.StartAsync();

    public async ValueTask DisposeAsync() => await _container.DisposeAsync();
}

public sealed class PostgresStorage(PostgresContainer container)
    : StorageBehaviour(new PostgresHarness(container.ConnectionString));

internal sealed class PostgresHarness(string connectionString) : StorageHarness
{
    // Identifiers with an embedded quote exercise the package's one quoting rule.
    private static readonly StorageTable OutboxIdentity = new("seam", "outbox\"messages");
    private static readonly StorageTable InboxIdentity = new("seam", "inbox");
    private static readonly StorageTable Receipts = new("seam", "receipts");

    public override string Name => "postgresql";
    public override bool SingleWriter => false;
    public override string OrdersTable => "seam.orders";
    public override string OutboxTable => PostgresSql.Quote(OutboxIdentity);
    public override string InboxTable => PostgresSql.Quote(InboxIdentity);

    public override async Task<DbConnection> OpenAsync(int? commandTimeoutSeconds = null)
    {
        var builder = new NpgsqlConnectionStringBuilder(connectionString);
        if (commandTimeoutSeconds is { } timeout)
            builder.CommandTimeout = timeout;
        var connection = new NpgsqlConnection(builder.ConnectionString);
        await connection.OpenAsync();
        return connection;
    }

    public override async Task<DbTransaction> BeginCallerTransactionAsync(DbConnection connection) =>
        await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted);

    public override async Task ResetAsync()
    {
        await using var connection = await OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            DROP SCHEMA IF EXISTS seam CASCADE;
            CREATE SCHEMA seam;
            CREATE TABLE seam.orders (id uuid PRIMARY KEY, note text NOT NULL, at timestamptz NOT NULL);
            {PostgresOutboxSchema.Create(OutboxIdentity)}
            {PostgresInboxSchema.Create(InboxIdentity)}
            {PostgresReceiptSchema.Create(Receipts)}
            """;
        await command.ExecuteNonQueryAsync();
    }

    public override IOutbox<TStore> Outbox<TStore>() => new PostgresOutbox<TStore>(OutboxIdentity);

    public override IOutboxDispatcher<TStore> Dispatcher<TStore>(
        IMessagePublisher publisher,
        OutboxDispatchOptions options,
        IOutboxFailurePolicy<TStore>? policy = null
    ) => new PostgresOutboxDispatcher<TStore>(OutboxIdentity, publisher, options, policy);

    public override IInbox<TStore> Inbox<TStore>() => new PostgresInbox<TStore>(InboxIdentity, TimeSpan.FromMinutes(5));

    public override IInboxProcessor<TStore> Processor<TStore>(TimeSpan retryDelay) =>
        new PostgresInbox<TStore>(InboxIdentity, retryDelay);

    public override Task<ReceiptAttempt> AcquireAsync(DbTransaction transaction, ReceiptKey key, string input) =>
        new PostgresReceipts(Receipts).AcquireAsync(transaction, key, input);

    public override Task RetainAsync(DbTransaction transaction, ReceiptKey key, string input, string result) =>
        new PostgresReceipts(Receipts).RetainAsync(transaction, key, input, result);

    public override ShopContext Context(DbConnection connection) =>
        new(new DbContextOptionsBuilder<ShopContext>().UseNpgsql(connection).Options, "seam");

    public override bool IsUniqueViolation(DbException exception) => PostgresErrors.IsUniqueViolation(exception);

    public override string DescribeError(DbException exception) =>
        $"{exception.GetType().Name} SqlState={exception.SqlState}";
}
