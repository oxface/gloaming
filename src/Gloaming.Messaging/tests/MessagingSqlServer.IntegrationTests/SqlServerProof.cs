using System.Data.Common;
using System.Text.Json;
using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.Messaging.SqlServer.IntegrationTests;

// One proof of what only SQL Server does: a fresh database with the Billing tables, reached through
// the storage suite's SqlClient harness, and the proof's own SQL. What every database does is in
// the shared suite, which the SqlClient and EfContext classes derive.
public abstract class SqlServerProof(SqlServerFixture sqlServer) : IAsyncLifetime
{
    protected const string Route = "billing.invoiced";
    protected const string Subscription = "billing";

    private SqlClientHarness<Billing>? _harness;

    // The store key: a plain type, since no context exists.
    public sealed class Billing;

    protected static CancellationToken Token => TestContext.Current.CancellationToken;

    protected SqlClientHarness<Billing> Harness =>
        _harness ?? throw new InvalidOperationException("The proof has not been initialized.");

    public async ValueTask InitializeAsync() =>
        _harness = await SqlServerBilling.SqlClientAsync<Billing>(
            sqlServer,
            readCommittedSnapshot: true,
            Token
        );

    public async ValueTask DisposeAsync()
    {
        if (_harness is not null)
            await _harness.DisposeAsync();
        GC.SuppressFinalize(this);
    }

    protected async Task EnqueueAsync(OutgoingMessage message)
    {
        await using var transaction = await Harness.BeginAsync();
        await Harness.Outbox.EnqueueAsync(transaction.Transaction, message, Token);
        await transaction.CommitAsync();
    }

    protected async Task<InboxReceiveResult> ReceiveAsync(IncomingMessage message)
    {
        await using var transaction = await Harness.BeginAsync();
        var result = await Harness.Inbox.ReceiveAsync(
            transaction.Transaction,
            Subscription,
            message,
            Token
        );
        await transaction.CommitAsync();
        return result;
    }

    // Runs the proof's own SQL, on the given transaction or on the harness's reading connection.
    protected async Task ExecuteAsync(string sql, DbTransaction? transaction = null)
    {
        await using var command = (transaction?.Connection ?? Harness.Reads).CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(Token);
    }

    // The statement may use @id.
    protected async Task<T> ScalarAsync<T>(string sql, Guid? id = null)
    {
        await using var command = Harness.Reads.CreateCommand();
        command.CommandText = sql;
        if (id is { } value)
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = "id";
            parameter.Value = value;
            command.Parameters.Add(parameter);
        }

        return (T)(await command.ExecuteScalarAsync(Token))!;
    }

    // Only fixed table names and predicates from the proofs are concatenated.
    protected async Task<int> CountAsync(string table, string? where = null) =>
        await ScalarAsync<int>(
            "SELECT COUNT(*) FROM " + table + (where is null ? "" : " WHERE " + where)
        );

    // The proof's database has the snapshot on. The change needs the database to itself.
    protected Task SetReadCommittedSnapshotAsync(bool on) =>
        ExecuteAsync(
            $"ALTER DATABASE CURRENT SET READ_COMMITTED_SNAPSHOT {(on ? "ON" : "OFF")} WITH ROLLBACK IMMEDIATE"
        );

    // The locks a transaction holds in the inbox or the outbox: its rows and index entries, plus
    // any lock on the whole table that is more than the intent to lock rows, and the pages it holds
    // an intent lock on.
    protected static Task<(int Rows, int Pages)> HeldInboxLocksAsync(DbTransaction transaction) =>
        HeldLocksAsync(transaction, "billing.inbox");

    protected static Task<(int Rows, int Pages)> HeldOutboxLocksAsync(DbTransaction transaction) =>
        HeldLocksAsync(transaction, "billing.[outbox]]messages]");

    // Only the fixed table names above are concatenated.
    private static async Task<(int Rows, int Pages)> HeldLocksAsync(
        DbTransaction transaction,
        string table
    )
    {
        await using var command = transaction.Connection!.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"""
            SELECT COUNT(CASE WHEN locks.resource_type <> 'PAGE' THEN 1 END),
                COUNT(CASE WHEN locks.resource_type = 'PAGE' THEN 1 END)
            FROM sys.dm_tran_locks AS locks
            LEFT JOIN sys.partitions AS part ON part.hobt_id = locks.resource_associated_entity_id
            WHERE locks.request_session_id = @@SPID AND locks.request_status = 'GRANT'
                AND ((locks.resource_type IN ('KEY', 'PAGE') AND part.object_id = OBJECT_ID('{table}'))
                    OR (locks.resource_type = 'OBJECT' AND locks.request_mode NOT IN ('IS', 'IX')
                        AND locks.resource_associated_entity_id = OBJECT_ID('{table}')))
            """;
        await using var reader = await command.ExecuteReaderAsync(Token);
        Assert.True(await reader.ReadAsync(Token));
        return (reader.GetInt32(0), reader.GetInt32(1));
    }

    protected static OutgoingMessage Message() =>
        new(Guid.NewGuid(), Route, Route, 1, JsonSerializer.SerializeToElement(new { amount = 7 }));

    protected static IncomingMessage Incoming(string producer = "orders") =>
        new(
            Guid.NewGuid(),
            producer,
            "orders.placed",
            1,
            JsonSerializer.SerializeToElement(new { amount = 7 }),
            "tenant-alpha"
        );
}
