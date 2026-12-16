using System.Text.Json;
using Gloaming.Messaging;
using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Samples.Wholesale.Sales;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Gloaming.Samples.Wholesale.IntegrationTests.Reservations.Broker;

// Composes: the Messaging outbox under Persistence RLS.
public sealed partial class SalesReplyTests
{
    [Fact(Timeout = 60_000)]
    public async Task ProcessorReadsQueuedMessageKeysOnlyForItsTransactionTenant()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        await using var proof = await SalesReplyProof.CreateAsync(postgres, rabbit, token);
        Guid alpha = Guid.NewGuid();
        Guid beta = Guid.NewGuid();
        await QueueAsync(proof.Runtime, WorkflowProof.Alpha, alpha, token);
        await QueueAsync(proof.Runtime, WorkflowProof.Beta, beta, token);

        Assert.Equal([alpha], await VisibleKeysAsync(proof.Runtime, WorkflowProof.Alpha, token));
        Assert.Equal([beta], await VisibleKeysAsync(proof.Runtime, WorkflowProof.Beta, token));
        Assert.Empty(await VisibleKeysAsync(proof.Runtime, null, token));

        // A repeated save reads the reply role's own saved outbox row back by key, sync and async.
        await using var services = proof.Services();
        await using (var scope = services.CreateAsyncScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<SalesDbContext>();
            await using var transaction = await database.Database.BeginTransactionAsync(token);
            new EfOutbox<SalesDbContext>(database).Enqueue(Outgoing());
            await database.SaveChangesAsync(token);
            Assert.Equal(0, await database.SaveChangesAsync(token));
            Assert.Equal(0, database.SaveChanges());
            await transaction.CommitAsync(token);
        }

        Assert.Equal(2, (await VisibleKeysAsync(proof.Runtime, WorkflowProof.Alpha, token)).Length);

        // The read ran as the restricted role: without SELECT on message_id it is denied.
        using var identifiers = new NpgsqlCommandBuilder();
        await proof.SqlAsync(
            "REVOKE SELECT (message_id) ON sales.outbox_messages FROM "
                + identifiers.QuoteIdentifier(
                    new NpgsqlConnectionStringBuilder(proof.Runtime).Username!
                ),
            token
        );
        await using (var scope = services.CreateAsyncScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<SalesDbContext>();
            await using var transaction = await database.Database.BeginTransactionAsync(token);
            new EfOutbox<SalesDbContext>(database).Enqueue(Outgoing());
            await database.SaveChangesAsync(token);
            var denied = await Assert.ThrowsAsync<PostgresException>(() =>
                database.SaveChangesAsync(token)
            );
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, denied.SqlState);
        }
    }

    private static OutgoingMessage Outgoing() =>
        new(
            Guid.NewGuid(),
            "inventory.reserve-stock",
            "inventory.reserve-stock",
            1,
            JsonSerializer.SerializeToElement(new { }),
            WorkflowProof.Alpha
        );

    private static async Task QueueAsync(
        string runtime,
        string tenant,
        Guid id,
        CancellationToken token
    )
    {
        await using var connection = new NpgsqlConnection(runtime);
        await connection.OpenAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await using var insert = new NpgsqlCommand(
            """
            SELECT set_config('app.tenant_key', @tenant, true);
            INSERT INTO sales.outbox_messages (message_id, destination, message_name, schema_version, payload, tenant_key, attempts)
            VALUES (@id, 'inventory.reserve-stock', 'inventory.reserve-stock', 1, '{}'::jsonb, @tenant, 0);
            """,
            connection,
            transaction
        );
        insert.Parameters.AddWithValue("tenant", tenant);
        insert.Parameters.AddWithValue("id", id);
        await insert.ExecuteNonQueryAsync(token);
        await transaction.CommitAsync(token);
    }

    private static async Task<Guid[]> VisibleKeysAsync(
        string runtime,
        string? tenant,
        CancellationToken token
    )
    {
        await using var connection = new NpgsqlConnection(runtime);
        await connection.OpenAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await using var read = new NpgsqlCommand(
            """
            SELECT set_config('app.tenant_key', @tenant, true);
            SELECT coalesce(array_agg(message_id), '{}') FROM sales.outbox_messages;
            """,
            connection,
            transaction
        );
        read.Parameters.AddWithValue("tenant", tenant ?? "");
        await using var reader = await read.ExecuteReaderAsync(token);
        await reader.NextResultAsync(token);
        await reader.ReadAsync(token);
        return reader.GetFieldValue<Guid[]>(0);
    }
}
