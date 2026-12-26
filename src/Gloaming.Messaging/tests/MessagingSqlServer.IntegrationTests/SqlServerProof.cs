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
