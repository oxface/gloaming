using System.Text.Json;
using Gloaming.Agents.EntityFrameworkCore;
using Gloaming.Agents.Workflows.EntityFrameworkCore;
using Gloaming.Conversations.EntityFrameworkCore;
using Gloaming.Samples.AgentPersistenceDemo;
using Gloaming.Tests.Infrastructure;
using Microsoft.Agents.AI;
using Npgsql;

namespace Gloaming.Agents.Postgres.Tests;

// PostgreSQL-only: a runtime role granted only SELECT and INSERT. SQL Server could express the
// same grants through a login and database user; SQLite has no roles or grants.
public sealed class PostgresRuntimeRoleTests(PostgreSqlFixture postgres)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task RuntimeLogin_WithOnlySelectAndInsert_AppendsAndReadsAndIsDeniedUpdateDeleteAndAlter()
    {
        var connection = await postgres.CreateDatabaseAsync(Token);
        await using (var created = DemoContext.Open(connection))
            await created.Database.EnsureCreatedAsync(Token);

        string role = "agent_" + Guid.NewGuid().ToString("N");
        string password = Guid.NewGuid().ToString("N");
        await using var setup = new NpgsqlConnection(connection);
        await setup.OpenAsync(Token);
        await using (
            var command = new NpgsqlCommand(
                $"CREATE ROLE {role} LOGIN PASSWORD '{password}'; GRANT USAGE ON SCHEMA documents TO {role}; GRANT SELECT, INSERT ON documents.agent_checkpoints, documents.agent_history, documents.conversation_entries TO {role}",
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
            await using var database = DemoContext.Open(runtime);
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

            Assert.Single(await transcript.ReadAsync(cancellationToken: Token));
            await using var native = new NpgsqlConnection(runtime);
            await native.OpenAsync(Token);
            foreach (
                string table in new[]
                {
                    "agent_checkpoints",
                    "agent_history",
                    "conversation_entries",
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
}
