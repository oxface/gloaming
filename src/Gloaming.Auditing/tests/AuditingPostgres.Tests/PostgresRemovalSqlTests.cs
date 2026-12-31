using Gloaming.Auditing.Behaviour;
using Gloaming.Auditing.TestSupport;
using Gloaming.Tests.Infrastructure;
using Npgsql;

namespace Gloaming.Auditing.Postgres.Tests;

public sealed class PostgresRemovalSqlTests(PostgreSqlFixture postgres)
    : RemovalSqlBehaviour(new PostgreSqlDatabase(postgres), Sql)
{
    private const string Sql = """
        DELETE FROM operations.audit_entries
        WHERE id IN (
            SELECT id FROM operations.audit_entries
            WHERE occurred_at < @before ORDER BY occurred_at LIMIT 1000);
        """;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Statement_UnderALoginWithOnlySelectAndDelete_DeletesOldEntriesAndTheLoginCannotWrite()
    {
        var provider = new PostgreSqlDatabase(postgres);
        string connection = await RemovalDatabase.CreateAsync(provider, Token);
        var before = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        await RemovalDatabase.StoreAsync(provider, connection, [before.AddDays(-1), before], Token);
        string role = "maintenance_" + Guid.NewGuid().ToString("N");
        string password = Guid.NewGuid().ToString("N");
        await using var setup = new NpgsqlConnection(connection);
        await setup.OpenAsync(Token);
        await using (
            var create = new NpgsqlCommand(
                $"CREATE ROLE {role} LOGIN PASSWORD '{password}'; GRANT USAGE ON SCHEMA operations TO {role}; GRANT SELECT, DELETE ON operations.audit_entries TO {role}",
                setup
            )
        )
            await create.ExecuteNonQueryAsync(Token);

        try
        {
            string maintenance = new NpgsqlConnectionStringBuilder(connection)
            {
                Username = role,
                Password = password,
                Pooling = false,
            }.ConnectionString;

            Assert.Equal(
                1,
                await RemovalDatabase.RemoveAsync(provider, maintenance, Sql, before, Token)
            );
            Assert.Equal([before], await RemovalDatabase.TimesAsync(provider, connection, Token));
            await using var session = new NpgsqlConnection(maintenance);
            await session.OpenAsync(Token);
            await using var write = new NpgsqlCommand(
                "UPDATE operations.audit_entries SET outcome = 'rewritten'",
                session
            );
            var denied = await Assert.ThrowsAsync<PostgresException>(() =>
                write.ExecuteNonQueryAsync(Token)
            );
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, denied.SqlState);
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
