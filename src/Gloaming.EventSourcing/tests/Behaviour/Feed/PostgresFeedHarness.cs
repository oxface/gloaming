using System.Collections.Concurrent;
using System.Data.Common;
using System.Diagnostics;
using Gloaming.EventSourcing.Postgres;
using Gloaming.Tests.Infrastructure;
using Npgsql;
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

    // A check of the installation raises an exception; one of the entries table is a constraint.
    public override bool IsFeedRefusal(DbException exception) =>
        exception
            is PostgresException
            {
                SqlState: PostgresErrorCodes.RaiseException or PostgresErrorCodes.CheckViolation
            };

    // The consumer creates the schema, so an empty one stays.
    public override string FeedObjectsSql => """
        SELECT relname FROM pg_class WHERE relnamespace = 'feed'::regnamespace
        UNION ALL
        SELECT proname FROM pg_proc WHERE pronamespace = 'feed'::regnamespace
        UNION ALL
        SELECT tgname FROM pg_trigger WHERE NOT tgisinternal
        """;

    // Npgsql's tracing hands each command it executes on this data source to the callback.
    public override async Task<RecordedSession> RecordAsync(string connection, int timeoutSeconds)
    {
        var timeouts = new ConcurrentQueue<int>();
        var builder = new NpgsqlDataSourceBuilder(
            new NpgsqlConnectionStringBuilder(connection)
            {
                CommandTimeout = timeoutSeconds,
            }.ConnectionString
        );
        builder.ConfigureTracing(tracing =>
            tracing.ConfigureCommandEnrichmentCallback(
                (_, command) => timeouts.Enqueue(command.CommandTimeout)
            )
        );
        var source = builder.Build();
        var listener = new ActivityListener
        {
            ShouldListenTo = activities => activities.Name == "Npgsql",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) =>
                ActivitySamplingResult.AllData,
        };
        ActivitySource.AddActivityListener(listener);
        var session = await source.OpenConnectionAsync(TestContext.Current.CancellationToken);
        return new(session, () => [.. timeouts], source, listener);
    }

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
        return new NpgsqlConnectionStringBuilder(connection)
        {
            Username = role,
            Password = password,
        }.ConnectionString;
    }
}
