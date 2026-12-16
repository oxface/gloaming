using System.Data.Common;
using Gloaming.CommandReceipts.Postgres;
using Gloaming.CommandReceipts.TestSupport;
using Gloaming.Tests.Infrastructure;
using Npgsql;

namespace Gloaming.CommandReceipts.Postgres.Tests;

public sealed class PostgresReceiptBehaviour(PostgreSqlFixture postgres)
    : ReceiptBehaviour(new PostgresHarness(postgres));

// Each test gets a new database in the shared container. The schema name contains a quote, so
// the store's quoting is exercised.
internal sealed class PostgresHarness(PostgreSqlFixture postgres) : ReceiptHarness
{
    internal static readonly PostgresCommandReceipts Store = new("receipt\"proof", "results");

    private string connectionString = "";

    public override string ReceiptTable => "\"receipt\"\"proof\".results";

    public string ConnectionString => connectionString;

    public override async Task CreateDatabaseAsync(CancellationToken cancellationToken)
    {
        connectionString = await postgres.CreateDatabaseAsync(cancellationToken);
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            CREATE SCHEMA "receipt""proof";
            {Store.CreateTableSql()}
            CREATE TABLE effects (id text PRIMARY KEY);
            """;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public override async Task<DbConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        return connection;
    }

    // The default level, as a caller begins it.
    public override async Task<DbTransaction> BeginAsync(
        DbConnection connection,
        CancellationToken cancellationToken
    ) => await connection.BeginTransactionAsync(cancellationToken);

    public override Task<CommandReceiptContent?> AcquireAsync(
        DbTransaction transaction,
        CommandReceiptKey key,
        string input,
        CancellationToken cancellationToken
    ) => Store.AcquireAsync(transaction, key, input, cancellationToken);

    public override Task RetainAsync(
        DbTransaction transaction,
        CommandReceiptKey key,
        string input,
        CommandReceiptContent result,
        CancellationToken cancellationToken
    ) => Store.RetainAsync(transaction, key, input, result, cancellationToken);

    public override Task WaitForLockWaiterAsync(CancellationToken cancellationToken) =>
        WaitForLockWaiterAsync(connectionString, cancellationToken);

    internal static async Task WaitForLockWaiterAsync(
        string connectionString,
        CancellationToken cancellationToken
    )
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(deadline.Token);
        await using var command = new NpgsqlCommand(
            "SELECT count(*) FROM pg_locks WHERE locktype = 'advisory' AND NOT granted AND database = (SELECT oid FROM pg_database WHERE datname = current_database())",
            connection
        );
        while ((long)(await command.ExecuteScalarAsync(deadline.Token))! == 0)
            await Task.Delay(25, deadline.Token);
    }
}
