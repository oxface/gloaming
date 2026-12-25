using System.Data.Common;
using Gloaming.CommandReceipts.Postgres;
using Gloaming.CommandReceipts.Sqlite;
using Gloaming.CommandReceipts.SqlServer;
using Gloaming.Messaging.Postgres;
using Gloaming.Messaging.Sqlite;
using Gloaming.Messaging.SqlServer;
using Gloaming.Tests.Infrastructure;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Gloaming.StorageCompositionTests;

public sealed class PostgresRegisteredStorage(PostgreSqlFixture postgres)
    : RegisteredStorageBehaviour
{
    protected override string Schema => "public";

    protected override string CreateOutboxSql =>
        PostgresMessagingSchema.CreateOutboxTableSql(new(Schema, "sales_outbox"));

    protected override string CreateReceiptsSql =>
        new PostgresCommandReceipts(Schema, "sales_receipts").CreateTableSql();

    protected override async Task<DbConnection> OpenAsync()
    {
        var token = TestContext.Current.CancellationToken;
        var connection = new NpgsqlConnection(await postgres.CreateDatabaseAsync(token));
        await connection.OpenAsync(token);
        return connection;
    }

    protected override void Register<TStore>(IServiceCollection services)
    {
        services.AddPostgresOutbox<TStore>(new(Schema, "sales_outbox"));
        services.AddPostgresCommandReceipts<TStore>(Schema, "sales_receipts");
    }
}

public sealed class SqlServerRegisteredStorage(SqlServerFixture sqlServer)
    : RegisteredStorageBehaviour
{
    protected override string Schema => "dbo";

    protected override string CreateOutboxSql =>
        SqlServerMessagingSchema.CreateOutboxTableSql(new(Schema, "sales_outbox"));

    protected override string CreateReceiptsSql =>
        new SqlServerCommandReceipts(Schema, "sales_receipts").CreateTableSql();

    protected override async Task<DbConnection> OpenAsync()
    {
        var token = TestContext.Current.CancellationToken;
        var connection = new SqlConnection(await sqlServer.CreateDatabaseAsync(token));
        await connection.OpenAsync(token);
        return connection;
    }

    protected override void Register<TStore>(IServiceCollection services)
    {
        services.AddSqlServerOutbox<TStore>(new(Schema, "sales_outbox"));
        services.AddSqlServerCommandReceipts<TStore>(Schema, "sales_receipts");
    }
}

public sealed class SqliteRegisteredStorage : RegisteredStorageBehaviour
{
    protected override string Schema => "main";

    protected override string CreateOutboxSql =>
        SqliteMessagingSchema.CreateOutboxTableSql(new(Schema, "sales_outbox"));

    protected override string CreateReceiptsSql =>
        new SqliteCommandReceipts(Schema, "sales_receipts").CreateTableSql();

    protected override async Task<DbConnection> OpenAsync()
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        return connection;
    }

    protected override void Register<TStore>(IServiceCollection services)
    {
        services.AddSqliteOutbox<TStore>(new(Schema, "sales_outbox"));
        services.AddSqliteCommandReceipts<TStore>(Schema, "sales_receipts");
    }
}
