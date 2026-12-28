using System.Transactions;
using Gloaming.Messaging.Postgres;
using Gloaming.Messaging.TestSupport;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using static Gloaming.Messaging.OutboxPostgres.Tests.OutboxProof;
using IsolationLevel = System.Data.IsolationLevel;

namespace Gloaming.Messaging.OutboxPostgres.Tests;

// Enqueue inserts at once on the caller's transaction, which the caller commits or rolls back with
// its business writes.
public sealed class ProducerTests(PostgreSqlFixture postgres)
{
    [Fact]
    public async Task Enqueue_UnderTenantRowSecurityWithOnlyAnInsertGrant_IsStoredForItsTenantAndDeniedForAnother()
    {
        string connection = await DatabaseAsync(postgres);
        string role = "producer_" + Guid.NewGuid().ToString("N");
        await SqlAsync(
            connection,
            $"""
            CREATE ROLE "{role}" LOGIN PASSWORD 'producer-proof' NOSUPERUSER NOBYPASSRLS;
            GRANT USAGE ON SCHEMA messages TO "{role}";
            GRANT INSERT ON messages.pending TO "{role}";
            ALTER TABLE messages.pending ENABLE ROW LEVEL SECURITY;
            CREATE POLICY tenant ON messages.pending USING (tenant_key = 'tenant-alpha');
            """
        );
        string restricted = new NpgsqlConnectionStringBuilder(connection)
        {
            Username = role,
            Password = "producer-proof",
        }.ConnectionString;

        var own = await EnqueueAsync(restricted);
        var denied = await Assert.ThrowsAsync<PostgresException>(() =>
            EnqueueAsync(
                restricted,
                new(Guid.NewGuid(), "exports", "render", 1, Message().Payload, "tenant-beta")
            )
        );

        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, denied.SqlState);
        await using var owner = Context(connection);
        Assert.Equal(
            own.MessageId,
            (await owner.Set<OutboxRow>().AsNoTracking().SingleAsync(Token)).MessageId
        );
    }
}
