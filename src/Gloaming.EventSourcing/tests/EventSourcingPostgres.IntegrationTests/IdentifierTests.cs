using System.Text;
using System.Text.Json;
using Gloaming.EventSourcing.EntityFrameworkCore.Postgres;

namespace Gloaming.EventSourcing.Postgres.IntegrationTests;

public sealed class IdentifierTests
{
    private const string Rule =
        "Use a nonblank identifier of at most 63 ASCII letters, digits or underscores, starting with a letter or underscore.";

    public static TheoryData<string> Accepted => [new string('a', 63), "_" + new string('9', 62)];

    public static TheoryData<string> Rejected =>
        [
            new string('a', 64),
            "feed\0shadow",
            "9feed",
            new string('é', 31) + "a",
            "",
            "   ",
            "\t\u00A0",
        ];

    [Theory]
    [MemberData(nameof(Accepted))]
    public void LocationsSourcesAndCursorsKeepIdentifiersOfAtMost63Bytes(string name)
    {
        Assert.Equal(63, Encoding.UTF8.GetByteCount(name));

        Assert.Equal(name, new EventFeedLocation(name, Guid.NewGuid()).Schema);
        var source = new EventFeedSource(name, name, name, [name], name, [name]);
        Assert.Equal(
            [name, name, name, name, name, name],
            [
                source.Name,
                source.Schema,
                source.Table,
                source.StreamKeyColumns.Single(),
                source.VersionColumn,
                source.EventKeyColumns.Single(),
            ]
        );
        Assert.NotNull(FeedCursor.Parse(Cursor(name)));
    }

    [Theory]
    [MemberData(nameof(Rejected))]
    public void LocationsSourcesAndCursorsRejectOtherIdentifiersWithTheRuleForThatParameter(
        string name
    )
    {
        AssertRule("schema", () => new EventFeedLocation(name, Guid.NewGuid()));
        AssertRule("name", () => Source(name: name));
        AssertRule("schema", () => Source(schema: name));
        AssertRule("table", () => Source(table: name));
        AssertRule("streamKeyColumns", () => Source(streamKey: name));
        AssertRule("versionColumn", () => Source(version: name));
        AssertRule("eventKeyColumns", () => Source(eventKey: name));
        AssertRule("value", () => FeedCursor.Parse(Cursor(name)));
    }

    [Fact]
    public void LocationRejectsNullSchemaWithItsParameterName()
    {
        Assert.Throws<ArgumentNullException>("schema", () =>
            new EventFeedLocation(null!, Guid.NewGuid())
        );
    }

    [Theory]
    [InlineData("stream")]
    [InlineData("bad-name")]
    public void SourceReportsTheShapeRuleForDuplicateStreamKeyColumns(string column)
    {
        var error = Assert.Throws<ArgumentException>("streamKeyColumns", () =>
            new EventFeedSource("orders", "app", "events", [column, column], "version", ["id"])
        );
        AssertShapeRule(error);
    }

    [Theory]
    [InlineData("id")]
    [InlineData("bad-name")]
    public void SourceReportsTheShapeRuleForDuplicateEventKeyColumns(string column)
    {
        var error = Assert.Throws<ArgumentException>("eventKeyColumns", () =>
            new EventFeedSource("orders", "app", "events", ["stream"], "version", [column, column])
        );
        AssertShapeRule(error);
    }

    [Fact]
    public void SourceKeepsDistinctKeyColumnsInTheSpecifiedOrder()
    {
        var source = new EventFeedSource(
            "orders",
            "app",
            "events",
            ["tenant_id", "stream_id"],
            "version",
            ["tenant_id", "event_id"]
        );

        Assert.Equal(["tenant_id", "stream_id"], source.StreamKeyColumns);
        Assert.Equal(["tenant_id", "event_id"], source.EventKeyColumns);
    }

    private static void AssertShapeRule(ArgumentException error) =>
        Assert.Equal(
            new ArgumentException(
                "Use one to eight distinct native key columns.",
                error.ParamName
            ).Message,
            error.Message
        );

    private static EventFeedSource Source(
        string name = "orders",
        string schema = "app",
        string table = "events",
        string streamKey = "stream",
        string version = "version",
        string eventKey = "id"
    ) => new(name, schema, table, [streamKey], version, [eventKey]);

    private static string Cursor(string source) =>
        Convert.ToBase64String(
            JsonSerializer.SerializeToUtf8Bytes(
                new
                {
                    Protocol = 1,
                    FeedId = Guid.NewGuid(),
                    Position = 1L,
                    Source = source,
                    Stream = "[\"stream\"]",
                    Version = 1L,
                    Event = "[1]",
                }
            )
        );

    private static void AssertRule(string parameter, Func<object> create)
    {
        var error = Assert.Throws<ArgumentException>(create);
        Assert.Equal(parameter, error.ParamName);
        Assert.Equal(new ArgumentException(Rule, parameter).Message, error.Message);
    }
}
