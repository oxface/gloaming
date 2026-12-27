using Gloaming.EventSourcing.Postgres;
using Gloaming.Tests.Infrastructure;
using static Gloaming.EventSourcing.FeedProof.FeedConsumer;

namespace Gloaming.EventSourcing.FeedBehaviour;

public sealed class PostgresFeedHarness(PostgreSqlFixture postgres)
    : FeedHarness(new PostgreSqlDatabase(postgres))
{
    public static readonly EventFeedLocation FeedLocation = PostgresLocation;

    public override EventFeedLocation Location => FeedLocation;
    public override string SourceSchema => "app";
    public override EventFeed Feed { get; } = new PostgresEventFeed(FeedLocation);

    public override string InstallSql(IEnumerable<EventFeedSource> sources) =>
        PostgresEventFeedSchema.CreateFeedSql(FeedLocation, sources);

    protected override string SchemaSql => PostgresSchema;

    public override string FeedTable(string name) => "feed." + name;

    public override string JsonParameter(string name) => $"CAST(@{name} AS jsonb)";

    public override object Uuid(Guid id) => id;

    public override object Instant(DateTimeOffset at) => at;

    public override string ObservationSql => """
        SELECT a.generation AS active_generation, c.definition AS definition_id, c.cursor
        FROM (VALUES (CAST(@name AS text), CAST(@generation AS text))) AS requested(name, generation)
        LEFT JOIN "feed".projection_active AS a ON a.name = requested.name
        LEFT JOIN "feed".projection_checkpoints AS c
            ON c.name = requested.name AND c.generation = requested.generation
        """;

    // A login granted only the README's observer privileges.
    public override async Task<string> ObserverAsync(string connection)
    {
        // Both interpolated values are test-local; the variable parts are hexadecimal digits.
        string role = $"projection_observer_{Guid.NewGuid():N}";
        string password = Guid.NewGuid().ToString("N");
        await SqlAsync(
            connection,
            $"""
            CREATE ROLE {role} LOGIN PASSWORD '{password}';
            GRANT USAGE ON SCHEMA "feed" TO {role};
            GRANT SELECT (name, generation) ON "feed".projection_active TO {role};
            GRANT SELECT (name, generation, definition, cursor) ON "feed".projection_checkpoints TO {role};
            """
        );
        return new Npgsql.NpgsqlConnectionStringBuilder(connection)
        {
            Username = role,
            Password = password,
        }.ConnectionString;
    }
}
