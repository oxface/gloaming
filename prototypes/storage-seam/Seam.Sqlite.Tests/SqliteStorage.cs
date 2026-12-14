using System.Data.Common;
using Gloaming.Messaging;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Seam.Behaviour;
using Seam.Contracts;
using Seam.Sqlite;

namespace Seam.Sqlite.Tests;

/// <summary>No container: each test gets a fresh database file in WAL mode.</summary>
public sealed class SqliteStorage() : StorageBehaviour(new SqliteHarness());

internal sealed class SqliteHarness : StorageHarness
{
    private static readonly StorageTable OutboxIdentity = new("main", "outbox\"messages");
    private static readonly StorageTable InboxIdentity = new("main", "inbox");
    private static readonly StorageTable Receipts = new("main", "receipts");
    private string _path = "";

    public override string Name => "sqlite";
    public override bool SingleWriter => true;
    public override string OrdersTable => "orders";
    public override string OutboxTable => SqliteSql.Quote(OutboxIdentity);
    public override string InboxTable => SqliteSql.Quote(InboxIdentity);

    public override async Task<DbConnection> OpenAsync(int? commandTimeoutSeconds = null)
    {
        var builder = new SqliteConnectionStringBuilder { DataSource = _path };
        if (commandTimeoutSeconds is { } timeout)
            builder.DefaultTimeout = timeout;
        var connection = new SqliteConnection(builder.ConnectionString);
        await connection.OpenAsync();
        return connection;
    }

    // Deferred is the worst case for the package: it must take the write lock itself.
    public override Task<DbTransaction> BeginCallerTransactionAsync(DbConnection connection) =>
        Task.FromResult<DbTransaction>(((SqliteConnection)connection).BeginTransaction(deferred: true));

    public override async Task ResetAsync()
    {
        string directory = Environment.GetEnvironmentVariable("SEAM_SQLITE_DIR") ?? Path.GetTempPath();
        _path = Path.Combine(directory, $"seam-{Guid.NewGuid():N}.db");
        await using var connection = await OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            PRAGMA journal_mode = WAL;
            CREATE TABLE orders (id PRIMARY KEY, note TEXT NOT NULL, at);
            {SqliteOutboxSchema.Create(OutboxIdentity)}
            {SqliteInboxSchema.Create(InboxIdentity)}
            {SqliteReceiptSchema.Create(Receipts)}
            """;
        await command.ExecuteNonQueryAsync();
        await using var version = connection.CreateCommand();
        version.CommandText = "SELECT sqlite_version()";
        string? report = Environment.GetEnvironmentVariable("SEAM_REPORT");
        if (report is not null && !File.Exists(report + ".sqlite-version"))
            File.WriteAllText(report + ".sqlite-version", (string)(await version.ExecuteScalarAsync())!);
    }

    public override IOutbox<TStore> Outbox<TStore>() => new SqliteOutbox<TStore>(OutboxIdentity);

    public override IOutboxDispatcher<TStore> Dispatcher<TStore>(
        IMessagePublisher publisher,
        OutboxDispatchOptions options,
        IOutboxFailurePolicy<TStore>? policy = null
    ) => new SqliteOutboxDispatcher<TStore>(OutboxIdentity, publisher, options, policy);

    public override IInbox<TStore> Inbox<TStore>() => new SqliteInbox<TStore>(InboxIdentity, TimeSpan.FromMinutes(5));

    public override IInboxProcessor<TStore> Processor<TStore>(TimeSpan retryDelay) =>
        new SqliteInbox<TStore>(InboxIdentity, retryDelay);

    public override Task<ReceiptAttempt> AcquireAsync(DbTransaction transaction, ReceiptKey key, string input) =>
        new SqliteReceipts(Receipts).AcquireAsync(transaction, key, input);

    public override Task RetainAsync(DbTransaction transaction, ReceiptKey key, string input, string result) =>
        new SqliteReceipts(Receipts).RetainAsync(transaction, key, input, result);

    public override ShopContext Context(DbConnection connection) =>
        new(new DbContextOptionsBuilder<ShopContext>().UseSqlite(connection).Options, null);

    public override bool IsUniqueViolation(DbException exception) => SqliteErrors.IsUniqueViolation(exception);

    public override string DescribeError(DbException exception) =>
        exception is SqliteException sqlite
            ? $"SqliteException code={sqlite.SqliteErrorCode} extended={sqlite.SqliteExtendedErrorCode}"
            : exception.GetType().Name;
}
