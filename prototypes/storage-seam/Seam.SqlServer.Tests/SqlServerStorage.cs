using System.Data;
using System.Data.Common;
using Gloaming.Messaging;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Seam.Behaviour;
using Seam.Contracts;
using Seam.SqlServer;
using Testcontainers.MsSql;
using Xunit;

[assembly: AssemblyFixture(typeof(Seam.SqlServer.Tests.SqlServerContainer))]

namespace Seam.SqlServer.Tests;

public sealed class SqlServerContainer : IAsyncLifetime
{
    private readonly MsSqlContainer _container = new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-latest").Build();

    public string ConnectionString => _container.GetConnectionString();

    public async ValueTask InitializeAsync() => await _container.StartAsync();

    public async ValueTask DisposeAsync() => await _container.DisposeAsync();
}

public sealed class SqlServerStorage(SqlServerContainer container)
    : StorageBehaviour(new SqlServerHarness(container.ConnectionString));

internal sealed class SqlServerHarness(string connectionString) : StorageHarness
{
    private static readonly StorageTable OutboxIdentity = new("seam", "outbox]messages");
    private static readonly StorageTable InboxIdentity = new("seam", "inbox");
    private static readonly StorageTable Receipts = new("seam", "receipts");

    public override string Name => "sqlserver";
    public override bool SingleWriter => false;
    public override string OrdersTable => "seam.orders";
    public override string OutboxTable => SqlServerSql.Quote(OutboxIdentity);
    public override string InboxTable => SqlServerSql.Quote(InboxIdentity);

    public override async Task<DbConnection> OpenAsync(int? commandTimeoutSeconds = null)
    {
        var builder = new SqlConnectionStringBuilder(connectionString);
        if (commandTimeoutSeconds is { } timeout)
            builder.CommandTimeout = timeout;
        var connection = new SqlConnection(builder.ConnectionString);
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
            DROP TABLE IF EXISTS seam.orders, {SqlServerSql.Quote(OutboxIdentity)}, {SqlServerSql.Quote(InboxIdentity)}, {SqlServerSql.Quote(Receipts)};
            IF SCHEMA_ID('seam') IS NULL EXEC('CREATE SCHEMA seam');
            """;
        await command.ExecuteNonQueryAsync();
        command.CommandText = $"""
            CREATE TABLE seam.orders (id uniqueidentifier PRIMARY KEY, note nvarchar(max) NOT NULL, at datetimeoffset NOT NULL);
            {SqlServerOutboxSchema.Create(OutboxIdentity)}
            {SqlServerInboxSchema.Create(InboxIdentity)}
            {SqlServerReceiptSchema.Create(Receipts)}
            """;
        await command.ExecuteNonQueryAsync();
    }

    public override IOutbox<TStore> Outbox<TStore>() => new SqlServerOutbox<TStore>(OutboxIdentity);

    public override IOutboxDispatcher<TStore> Dispatcher<TStore>(
        IMessagePublisher publisher,
        OutboxDispatchOptions options,
        IOutboxFailurePolicy<TStore>? policy = null
    ) => new SqlServerOutboxDispatcher<TStore>(OutboxIdentity, publisher, options, policy);

    public override IInbox<TStore> Inbox<TStore>() => new SqlServerInbox<TStore>(InboxIdentity, TimeSpan.FromMinutes(5));

    public override IInboxProcessor<TStore> Processor<TStore>(TimeSpan retryDelay) =>
        new SqlServerInbox<TStore>(InboxIdentity, retryDelay);

    public override Task<ReceiptAttempt> AcquireAsync(DbTransaction transaction, ReceiptKey key, string input) =>
        new SqlServerReceipts(Receipts).AcquireAsync(transaction, key, input);

    public override Task RetainAsync(DbTransaction transaction, ReceiptKey key, string input, string result) =>
        new SqlServerReceipts(Receipts).RetainAsync(transaction, key, input, result);

    public override ShopContext Context(DbConnection connection) =>
        new(new DbContextOptionsBuilder<ShopContext>().UseSqlServer(connection).Options, "seam");

    public override bool IsUniqueViolation(DbException exception) => SqlServerErrors.IsUniqueViolation(exception);

    public override string DescribeError(DbException exception) =>
        exception is SqlException sql
            ? $"SqlException Number={sql.Number}"
            : exception.GetType().Name;
}
