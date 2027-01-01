using System.Text.Json;
using Gloaming.Agents.Behaviour;
using Gloaming.Agents.EntityFrameworkCore;
using Gloaming.Agents.Workflows.EntityFrameworkCore;
using Gloaming.Conversations.EntityFrameworkCore;
using Gloaming.Samples.AgentPersistenceDemo;
using Gloaming.Tests.Infrastructure;
using Microsoft.Agents.AI;
using Npgsql;

namespace Gloaming.Agents.Postgres.Tests;

// PostgreSQL-only: a runtime role granted only SELECT and INSERT, and UPDATE on the one column of the
// heads that an append changes. SQL Server could express the
// same grants through a login and database user; SQLite has no roles or grants.
public sealed class PostgresRuntimeRoleTests(PostgreSqlFixture postgres)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task RuntimeLogin_WithTheDocumentedGrants_AppendsAndReadsAndIsDeniedEveryOtherChange()
    {
        var connection = await postgres.CreateDatabaseAsync(Token);
        await using (var created = Open(connection))
            await created.Database.EnsureCreatedAsync(Token);

        string role = "agent_" + Guid.NewGuid().ToString("N");
        string password = Guid.NewGuid().ToString("N");
        await using var setup = new NpgsqlConnection(connection);
        await setup.OpenAsync(Token);
        await using (
            var command = new NpgsqlCommand(
                $"CREATE ROLE {role} LOGIN PASSWORD '{password}'; GRANT USAGE ON SCHEMA documents TO {role}; GRANT SELECT, INSERT ON documents.agent_checkpoints, documents.agent_history, documents.conversation_entries, documents.conversation_heads TO {role}; GRANT UPDATE (last_sequence) ON documents.conversation_heads TO {role}",
                setup
            )
        )
            await command.ExecuteNonQueryAsync(Token);

        try
        {
            var runtime = new NpgsqlConnectionStringBuilder(connection)
            {
                Username = role,
                Password = password,
                Pooling = false,
            }.ConnectionString;
            await using var database = Open(runtime);
            var transcript = new EfConversationTranscript<DemoContext>(
                database,
                database.Contexts,
                "demo",
                "document"
            );
            await using (var transaction = await database.Database.BeginTransactionAsync(Token))
            {
                await new EfCheckpointStore<DemoContext>(
                    database,
                    database.Contexts,
                    "demo",
                    "document",
                    cancellationToken: Token
                ).CreateCheckpointAsync("session", JsonSerializer.SerializeToElement("value"));
                // The first append inserts the head and the second one updates it.
                for (int i = 0; i < 2; i++)
                    await transcript.AppendAsync(
                        Guid.NewGuid(),
                        "message",
                        1,
                        JsonSerializer.SerializeToElement("visible"),
                        DateTimeOffset.UtcNow,
                        Token
                    );

                var agent = new ChatClientAgent(
                    new RecordingClient(),
                    new ChatClientAgentOptions
                    {
                        Id = "independent-agent",
                        ChatHistoryProvider = new EfChatHistoryProvider<DemoContext>(
                            database,
                            database.Contexts,
                            database.Partition,
                            "document",
                            "editor"
                        ),
                    }
                );
                await agent.RunAsync(
                    "working",
                    await agent.CreateSessionAsync(Token),
                    cancellationToken: Token
                );
                await transaction.CommitAsync(Token);
            }

            Assert.Equal(2, (await transcript.ReadAsync(cancellationToken: Token)).Count);
            await using var native = new NpgsqlConnection(runtime);
            await native.OpenAsync(Token);
            foreach (
                string table in new[]
                {
                    "agent_checkpoints",
                    "agent_history",
                    "conversation_entries",
                    "conversation_heads",
                }
            )
            {
                foreach (
                    string sql in new[]
                    {
                        $"DELETE FROM documents.{table}",
                        $"UPDATE documents.{table} SET partition_key = 'rewritten'",
                        $"ALTER TABLE documents.{table} ADD COLUMN forbidden int",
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

    private static DemoContext Open(string connection) =>
        new(ConversationHeadsModel.Options(PostgreSqlDatabase.ModelOnly, connection));
}
