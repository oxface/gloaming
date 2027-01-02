using System.Text.Json;
using Gloaming.Agents.Behaviour;
using Gloaming.Agents.EntityFrameworkCore;
using Gloaming.Agents.Workflows.EntityFrameworkCore;
using Gloaming.Conversations.EntityFrameworkCore;
using Gloaming.Samples.AgentPersistenceDemo;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Gloaming.Agents.Postgres.Tests;

// PostgreSQL-only: the login of a removal, with SELECT and DELETE on the entries, the history snapshots
// and the checkpoints, and no right on the heads. PostgresRuntimeRoleTests shows that
// the application's own login can't delete.
public sealed class PostgresMaintenanceRoleTests(PostgreSqlFixture postgres)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task MaintenanceLogin_WithOnlySelectAndDelete_RemovesOldRowsAndIsDeniedInsertUpdateAndTheHeads()
    {
        var connection = await postgres.CreateDatabaseAsync(Token);
        await using (var owner = Open(connection))
        {
            await owner.Database.EnsureCreatedAsync(Token);
            await using var transaction = await owner.Database.BeginTransactionAsync(Token);
            for (int i = 0; i < 2; i++)
            {
                await Checkpoints(owner)
                    .CreateCheckpointAsync("session", JsonSerializer.SerializeToElement("value"));
                owner.Add(
                    new AgentHistorySnapshot
                    {
                        PartitionKey = "demo",
                        ConversationKey = "document",
                        AgentKey = "editor",
                        SessionKey = "session",
                        Id = $"{i}",
                        Messages = "[]",
                        RecordedAt = DateTimeOffset.UnixEpoch.AddDays(i),
                    }
                );
                await Transcript(owner)
                    .AppendAsync(
                        Guid.NewGuid(),
                        "message",
                        1,
                        JsonSerializer.SerializeToElement("visible"),
                        DateTimeOffset.UnixEpoch,
                        Token
                    );
            }

            await owner.SaveChangesAsync(Token);
            await transaction.CommitAsync(Token);
        }

        string role = "maintenance_" + Guid.NewGuid().ToString("N");
        string password = Guid.NewGuid().ToString("N");
        await using var setup = new NpgsqlConnection(connection);
        await setup.OpenAsync(Token);
        await using (
            var command = new NpgsqlCommand(
                $"CREATE ROLE {role} LOGIN PASSWORD '{password}'; GRANT USAGE ON SCHEMA documents TO {role}; GRANT SELECT, DELETE ON documents.conversation_entries, documents.agent_history, documents.agent_checkpoints TO {role}",
                setup
            )
        )
            await command.ExecuteNonQueryAsync(Token);

        try
        {
            var maintenance = new NpgsqlConnectionStringBuilder(connection)
            {
                Username = role,
                Password = password,
                Pooling = false,
            }.ConnectionString;
            await using var database = Open(maintenance);
            await using (var transaction = await database.Database.BeginTransactionAsync(Token))
            {
                Assert.Equal(
                    1,
                    await ConversationTranscriptRetention.DeleteBatchAsync(
                        database,
                        "demo",
                        DateTimeOffset.UtcNow,
                        100,
                        Token
                    )
                );
                Assert.Equal(
                    1,
                    await AgentHistoryRetention.DeleteBatchAsync(
                        database,
                        "demo",
                        "document",
                        [],
                        1,
                        DateTimeOffset.UtcNow,
                        100,
                        Token
                    )
                );
                Assert.Equal(
                    1,
                    await AgentCheckpointRetention.DeleteBatchAsync(
                        database,
                        "demo",
                        "document",
                        [],
                        1,
                        DateTimeOffset.UtcNow,
                        100,
                        Token
                    )
                );
                await transaction.CommitAsync(Token);
            }

            Assert.Equal("1", (await database.Set<AgentHistorySnapshot>().SingleAsync(Token)).Id);
            Assert.Single(await Checkpoints(database).RetrieveIndexAsync("session"));

            var last = Assert.Single(
                await Transcript(database).ReadAsync(cancellationToken: Token)
            );
            Assert.Equal(2, last.Sequence);
            await using var native = new NpgsqlConnection(maintenance);
            await native.OpenAsync(Token);
            foreach (
                string sql in new[]
                {
                    "INSERT INTO documents.conversation_entries SELECT * FROM documents.conversation_entries",
                    "UPDATE documents.conversation_entries SET partition_key = 'rewritten'",
                    "INSERT INTO documents.agent_history SELECT * FROM documents.agent_history",
                    "UPDATE documents.agent_history SET partition_key = 'rewritten'",
                    "INSERT INTO documents.agent_checkpoints SELECT * FROM documents.agent_checkpoints",
                    "UPDATE documents.agent_checkpoints SET partition_key = 'rewritten'",
                    "SELECT * FROM documents.conversation_heads",
                }
            )
            {
                await using var command = new NpgsqlCommand(sql, native);
                var error = await Assert.ThrowsAsync<PostgresException>(async () =>
                    await command.ExecuteNonQueryAsync(Token)
                );
                Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, error.SqlState);
            }
        }
        finally
        {
            await using var cleanup = new NpgsqlCommand(
                $"DROP OWNED BY {role}; DROP ROLE {role}",
                setup
            );
            await cleanup.ExecuteNonQueryAsync(CancellationToken.None);
        }
    }

    private static EfCheckpointStore<DemoContext> Checkpoints(DemoContext database) =>
        new(database, database.Contexts, "demo", "document", cancellationToken: Token);

    private static EfConversationTranscript<DemoContext> Transcript(DemoContext database) =>
        new(database, database.Contexts, "demo", "document");

    private static DemoContext Open(string connection) =>
        new(ConversationHeadsModel.Options(PostgreSqlDatabase.ModelOnly, connection));
}
