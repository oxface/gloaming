using System.Data.Common;
using System.Globalization;
using Gloaming.EventSourcing.Sqlite;
using Gloaming.Tests.Infrastructure;
using Microsoft.Data.Sqlite;
using static Gloaming.EventSourcing.FeedProof.FeedConsumer;

namespace Gloaming.EventSourcing.FeedBehaviour;

public sealed class SqliteFeedHarness(SqliteFixture sqlite)
    : FeedHarness(new SqliteDatabase(sqlite))
{
    public static readonly EventFeedLocation FeedLocation = new("main", FeedId);

    public override EventFeedLocation Location => FeedLocation;
    public override string SourceSchema => "main";
    public override EventFeed Feed { get; } = new SqliteEventFeed(FeedLocation);

    public override string InstallSql(IEnumerable<EventFeedSource> sources) =>
        SqliteEventFeedSchema.CreateFeedSql(FeedLocation, sources);

    protected override string SchemaSql => """
        CREATE TABLE ledger(id TEXT NOT NULL PRIMARY KEY, stream_id TEXT NOT NULL, version INTEGER NOT NULL,
            name TEXT NOT NULL, schema INTEGER NOT NULL, recorded_at TEXT NOT NULL, payload TEXT NOT NULL,
            UNIQUE(stream_id, version));
        CREATE TABLE reviews(tenant TEXT NOT NULL, id TEXT NOT NULL, review TEXT NOT NULL, version INTEGER NOT NULL,
            name TEXT NOT NULL, schema INTEGER NOT NULL, payload TEXT NOT NULL,
            PRIMARY KEY(tenant, id), UNIQUE(tenant, review, version));
        CREATE TABLE ledger_view(generation TEXT NOT NULL, id TEXT NOT NULL, amount INTEGER NOT NULL,
            PRIMARY KEY(generation, id));
        CREATE TABLE review_view(generation TEXT NOT NULL, tenant TEXT NOT NULL, review TEXT NOT NULL,
            amount INTEGER NOT NULL, PRIMARY KEY(generation, tenant, review));
        """;

    public override string FeedTable(string name) => "\"main\"." + name;

    public override string JsonParameter(string name) => "@" + name;

    public override object Uuid(Guid id) =>
        id.ToString("D", CultureInfo.InvariantCulture).ToUpperInvariant();

    public override object Instant(DateTimeOffset at) =>
        at.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFFzzz", CultureInfo.InvariantCulture);

    // SQLITE_CONSTRAINT_TRIGGER: the feed's checks raise it. A unique or primary key of the source
    // gives another extended code.
    public override bool IsFeedRefusal(DbException exception) =>
        exception is SqliteException { SqliteExtendedErrorCode: 1811 };

    public override string FeedObjectsSql => """
        SELECT name FROM main.sqlite_schema
        WHERE name IN ('feed_head', 'feed_entries', 'projection_checkpoints', 'projection_active')
           OR type = 'trigger'
        """;

    // A feed command is a plain ADO.NET command on the caller's connection.
    public override async Task<RecordedSession> RecordAsync(string connection, int timeoutSeconds)
    {
        var session = new RecordingSqliteConnection(
            new SqliteConnectionStringBuilder(connection)
            {
                DefaultTimeout = timeoutSeconds,
            }.ConnectionString
        );
        await session.OpenAsync(TestContext.Current.CancellationToken);
        return new(session, () => [.. session.Commands.Select(command => command.CommandTimeout)]);
    }

    public override string ObservationSql => """
        SELECT a.generation AS active_generation, c.definition AS definition_id, c.cursor
        FROM (SELECT @name AS name, @generation AS generation) AS requested
        LEFT JOIN "main".projection_active AS a ON a.name = requested.name
        LEFT JOIN "main".projection_checkpoints AS c
            ON c.name = requested.name AND c.generation = requested.generation
        """;
}
