using System.Data;
using System.Data.Common;
using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Tests.Infrastructure;
using Npgsql;

namespace Gloaming.Messaging.Postgres.Tests;

// A caller without EF: it opens each connection, begins and ends each transaction with Npgsql
// and creates the tables from its own DDL. Nothing is registered and no DbContext exists.
internal class NpgsqlHarness<TStore>(string connection, NpgsqlConnection reads)
    : PostgresBilling.Harness<TStore>(connection)
{
    private readonly List<NpgsqlConnection> _opened = [reads];

    public override DbConnection Reads => reads;

    public static async Task<NpgsqlHarness<TStore>> CreateAsync(PostgreSqlFixture postgres)
    {
        var (connection, reads) = await CreateDatabaseAsync(postgres, PostgresBilling.Ddl);
        return new(connection, reads);
    }

    // A harness whose sessions find, before PostgreSQL's own, a clock_timestamp() that moves a
    // second at every call. The tables' defaults are bound to PostgreSQL's when they are created.
    public static async Task<NpgsqlHarness<TStore>> CreateWithMovingClockAsync(
        PostgreSqlFixture postgres
    )
    {
        var (connection, reads) = await CreateDatabaseAsync(
            postgres,
            [
                .. PostgresBilling.Ddl,
                "CREATE SCHEMA moving",
                "CREATE SEQUENCE moving.calls",
                """
                CREATE FUNCTION moving.clock_timestamp() RETURNS timestamp with time zone
                LANGUAGE sql VOLATILE
                RETURN pg_catalog.clock_timestamp() + nextval('moving.calls') * interval '1 second'
                """,
            ]
        );
        var sessions = new NpgsqlConnectionStringBuilder(connection)
        {
            SearchPath = "moving,pg_catalog",
        };
        return new(sessions.ConnectionString, reads);
    }

    // A fresh database on the shared container, with the given migration applied.
    public static async Task<(string Connection, NpgsqlConnection Reads)> CreateDatabaseAsync(
        PostgreSqlFixture postgres,
        IEnumerable<string> ddl
    )
    {
        var token = TestContext.Current.CancellationToken;
        string connection = await postgres.CreateDatabaseAsync(token);
        var reads = new NpgsqlConnection(connection);
        await reads.OpenAsync(token);
        foreach (string statement in ddl)
        {
            await using var command = new NpgsqlCommand(statement, reads);
            await command.ExecuteNonQueryAsync(token);
        }

        return (connection, reads);
    }

    public override async Task<StorageTransaction> BeginAsync()
    {
        var session = await OpenAsync();
        return new CallerTransaction(
            await session.BeginTransactionAsync(
                IsolationLevel.ReadCommitted,
                TestContext.Current.CancellationToken
            )
        );
    }

    public override async Task<DbConnection> DispatchConnectionAsync() => await OpenAsync();

    public override async ValueTask DisposeAsync()
    {
        foreach (var each in _opened)
            await each.DisposeAsync();
    }

    private async Task<NpgsqlConnection> OpenAsync()
    {
        var session = new NpgsqlConnection(Connection);
        _opened.Add(session);
        await session.OpenAsync(TestContext.Current.CancellationToken);
        return session;
    }

    private sealed class CallerTransaction(NpgsqlTransaction transaction) : StorageTransaction
    {
        public override DbTransaction Transaction => transaction;

        public override Task CommitAsync() =>
            transaction.CommitAsync(TestContext.Current.CancellationToken);

        public override Task RollbackAsync() =>
            transaction.RollbackAsync(TestContext.Current.CancellationToken);

        public override ValueTask DisposeAsync() => transaction.DisposeAsync();
    }
}
