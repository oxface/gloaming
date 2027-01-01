using System.Data.Common;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Gloaming.Tests.Infrastructure;

public sealed class PostgreSqlDatabase : TestDatabase
{
    private readonly PostgreSqlFixture? _postgres;

    public PostgreSqlDatabase(PostgreSqlFixture postgres) => _postgres = postgres;

    private PostgreSqlDatabase() { }

    // The provider and its SQL syntax without a server, for proofs that build models and never
    // connect.
    public static PostgreSqlDatabase ModelOnly { get; } = new();

    public override DatabaseProvider Provider => DatabaseProvider.PostgreSql;

    public override Task<string> CreateDatabaseAsync(CancellationToken cancellationToken) =>
        _postgres?.CreateDatabaseAsync(cancellationToken)
        ?? throw new InvalidOperationException("The model-only harness creates no database.");

    public override DbContextOptionsBuilder Use(
        DbContextOptionsBuilder options,
        string connection
    ) => options.UseNpgsql(connection);

    public override DbContextOptionsBuilder UseRetries(
        DbContextOptionsBuilder options,
        string connection,
        int maxRetryCount
    ) => options.UseNpgsql(connection, provider => provider.EnableRetryOnFailure(maxRetryCount));

    public override DbException TransientFailure() =>
        new NpgsqlException("Exception while reading from stream", new IOException("reset"));

    public override string UnreachableConnection =>
        "Host=localhost;Port=1;Database=unused;Username=unused";

    public override DbConnection Connect(string connection) => new NpgsqlConnection(connection);

    public override string JsonColumnType => "jsonb";

    // Npgsql maps JsonElement to jsonb itself.
    public override PropertyBuilder<JsonElement> MapJson(PropertyBuilder<JsonElement> json) =>
        json.HasColumnType(JsonColumnType);

    public override string Quote(string identifier) => '"' + identifier.Replace("\"", "\"\"") + '"';

    public override string CurrentTimeSql => "clock_timestamp()";

    public override string JsonObjectSql(string name, int value) =>
        $"jsonb_build_object('{name}', {value})";

    public override bool IsUniqueViolation(DbException exception) =>
        exception.SqlState == PostgresErrorCodes.UniqueViolation;

    public override IServiceCollection AddEntityFramework(IServiceCollection services) =>
        services.AddEntityFrameworkNpgsql();

    public override string AddSecondsSql(string column, int seconds) =>
        $"{column} + INTERVAL '{seconds} seconds'";

    public override string JsonIntegerSql(string column, string member) =>
        $"({column} ->> '{member}')::int";

    public override bool IsCheckViolation(DbException exception) =>
        exception.SqlState == PostgresErrorCodes.CheckViolation;

    public override Task WaitForBlockedSessionAsync(
        string connection,
        CancellationToken cancellationToken
    ) => PostgreSqlSessions.WaitForBlockedAsync(connection, cancellationToken: cancellationToken);

    // Lasts until the transaction ends; a timed-out wait fails with lock_not_available (55P03).
    public override string LockWaitSql(int milliseconds) =>
        $"SET LOCAL lock_timeout = '{milliseconds}ms'";

    public override string LockTableSql(string schema, string table) =>
        $"LOCK TABLE {Table(schema, table)} IN ACCESS EXCLUSIVE MODE";

    public override string TextColumnLengthsSql(string schema, IEnumerable<string> tables) => $"""
        SELECT table_name || '.' || column_name || '='
            || coalesce(character_maximum_length::text, '') AS "Value"
        FROM information_schema.columns
        WHERE table_schema = {Literal(schema)}
            AND data_type IN ('character varying', 'text')
            AND table_name IN ({string.Join(", ", tables.Select(Literal))})
        """;

    private static string Literal(string value) => "'" + value.Replace("'", "''") + "'";
}
