using System.Text;
using System.Text.Json;
using Gloaming.EventSourcing.EntityFrameworkCore;

namespace Gloaming.EventSourcing.Tests;

// The neutral feed contract's argument rules, which every database package shares.
public sealed class FeedContractTests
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
    public void Identifier_At63Bytes_IsAcceptedInLocationsSourcesAndCursors(string name)
    {
        Assert.Equal(63, Encoding.UTF8.GetByteCount(name));

        Assert.Equal(name, new EventFeedLocation(name, Guid.NewGuid()).Schema);
        var source = new EventFeedSource(
            name,
            name,
            name,
            [new(name, EventFeedColumnType.WholeNumber)],
            [name],
            name,
            [name]
        );
        Assert.Equal(
            [name, name, name, name, name, name, name],
            [
                source.Name,
                source.Schema,
                source.Table,
                source.Columns.Single().Name,
                source.StreamKeyColumns.Single(),
                source.VersionColumn,
                source.EventKeyColumns.Single(),
            ]
        );
        Assert.NotNull(FeedCursor.Parse(Cursor(name)));
    }

    [Theory]
    [MemberData(nameof(Rejected))]
    public void Identifier_OutsideTheIdentifierRule_IsRejectedInLocationsSourcesColumnsAndCursors(
        string name
    )
    {
        AssertRule("schema", () => new EventFeedLocation(name, Guid.NewGuid()));
        AssertRule("name", () => Source(name: name));
        AssertRule("schema", () => Source(schema: name));
        AssertRule("table", () => Source(table: name));
        AssertRule("name", () => new EventFeedColumn(name, EventFeedColumnType.Text));
        AssertRule("streamKeyColumns", () => Source(streamKey: name));
        AssertRule("versionColumn", () => Source(version: name));
        AssertRule("eventKeyColumns", () => Source(eventKey: name));
        // A cursor is opaque: any malformed value is a format error, not an argument rule.
        Assert.Equal(
            "Unsupported feed cursor.",
            Assert.Throws<FormatException>(() => FeedCursor.Parse(Cursor(name))).Message
        );
    }

    [Fact]
    public void LocationSchema_WhenNull_IsRejectedNamingThatParameter()
    {
        Assert.Throws<ArgumentNullException>("schema", () =>
            new EventFeedLocation(null!, Guid.NewGuid())
        );
    }

    [Theory]
    [InlineData("stream")]
    [InlineData("bad-name")]
    public void DuplicateStreamKeyColumns_ValidlyNamedOrNot_AreRejectedByTheKeyColumnRule(
        string column
    )
    {
        var error = Assert.Throws<ArgumentException>("streamKeyColumns", () =>
            Source(streamKeys: [column, column])
        );
        AssertShapeRule(error);
    }

    [Theory]
    [InlineData("id")]
    [InlineData("bad-name")]
    public void DuplicateEventKeyColumns_ValidlyNamedOrNot_AreRejectedByTheKeyColumnRule(
        string column
    )
    {
        var error = Assert.Throws<ArgumentException>("eventKeyColumns", () =>
            Source(eventKeys: [column, column])
        );
        AssertShapeRule(error);
    }

    [Fact]
    public void KeyColumns_WhenDistinct_AreKeptInTheDeclaredOrder()
    {
        var source = Source(streamKeys: ["tenant", "stream"], eventKeys: ["tenant", "id"]);

        Assert.Equal(["tenant", "stream"], source.StreamKeyColumns);
        Assert.Equal(["tenant", "id"], source.EventKeyColumns);
    }

    // The envelope holds only declared columns, so every key and the version must be one; keys
    // render as JSON scalars a cursor can compare, and the version is an integer.
    [Theory]
    [InlineData(
        "streamKeyColumns",
        "missing",
        "Declare each key column as a text, UUID or integer source column."
    )]
    [InlineData(
        "streamKeyColumns",
        "payload",
        "Declare each key column as a text, UUID or integer source column."
    )]
    [InlineData(
        "eventKeyColumns",
        "recorded_at",
        "Declare each key column as a text, UUID or integer source column."
    )]
    [InlineData(
        "versionColumn",
        "stream",
        "Declare the version column as an integer source column."
    )]
    [InlineData(
        "versionColumn",
        "missing",
        "Declare the version column as an integer source column."
    )]
    public void KeyOrVersionColumn_UndeclaredOrOfTheWrongType_IsRejected(
        string parameter,
        string column,
        string message
    )
    {
        var error = Assert.Throws<ArgumentException>(parameter, () =>
            parameter switch
            {
                "streamKeyColumns" => Source(streamKeys: [column]),
                "eventKeyColumns" => Source(eventKeys: [column]),
                _ => Source(version: column),
            }
        );
        Assert.Equal(new ArgumentException(message, parameter).Message, error.Message);
    }

    [Fact]
    public void SourceColumns_EmptyDuplicatedOver32OrOfAnUnknownType_AreRejected()
    {
        foreach (
            EventFeedColumn[] columns in new[]
            {
                Array.Empty<EventFeedColumn>(),
                [new("id", EventFeedColumnType.Uuid), new("id", EventFeedColumnType.Text)],
                Enumerable
                    .Range(0, 33)
                    .Select(i => new EventFeedColumn($"c{i}", EventFeedColumnType.Text))
                    .ToArray(),
            }
        )
        {
            var error = Assert.Throws<ArgumentException>("columns", () =>
                new EventFeedSource(
                    "orders",
                    "app",
                    "events",
                    columns,
                    ["stream"],
                    "version",
                    ["id"]
                )
            );
            Assert.Equal(
                new ArgumentException(
                    "Declare one to 32 distinct source columns.",
                    "columns"
                ).Message,
                error.Message
            );
        }

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new EventFeedColumn("id", (EventFeedColumnType)99)
        );
    }

    [Fact]
    public void SourceSelection_EmptyOverMaxSourcesOrRepeatingANameOrTable_IsRefused() =>
        Assert.All(
            new EventFeedSource[][]
            {
                [],
                Selection(EventFeedSource.MaxSources + 1),
                [Source(table: "events"), Source(table: "reviews")],
                [Source(name: "orders"), Source(name: "reviews")],
            },
            selection =>
                Assert.Throws<ArgumentException>(() => EventFeedSource.ValidateSelection(selection))
        );

    [Fact]
    public void SourceSelection_OfDistinctNamesAndTablesUpToMaxSources_IsAccepted()
    {
        EventFeedSource.ValidateSelection(Selection(1));
        EventFeedSource.ValidateSelection(Selection(EventFeedSource.MaxSources));
        // One table name in two schemas names two tables.
        EventFeedSource.ValidateSelection([
            Source(name: "orders"),
            Source(name: "reviews", schema: "audit"),
        ]);
    }

    private static EventFeedSource[] Selection(int count) =>
        Enumerable.Range(0, count).Select(i => Source($"source{i}", table: $"events{i}")).ToArray();

    private static readonly EventFeedColumn[] Declared =
    [
        new("tenant", EventFeedColumnType.Text),
        new("id", EventFeedColumnType.Uuid),
        new("stream", EventFeedColumnType.Text),
        new("version", EventFeedColumnType.WholeNumber),
        new("recorded_at", EventFeedColumnType.Timestamp),
        new("payload", EventFeedColumnType.Json),
    ];

    private static void AssertShapeRule(ArgumentException error) =>
        Assert.Equal(
            new ArgumentException(
                "Use one to eight distinct key columns.",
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
        string eventKey = "id",
        string[]? streamKeys = null,
        string[]? eventKeys = null
    ) =>
        new(
            name,
            schema,
            table,
            Declared,
            streamKeys ?? [streamKey],
            version,
            eventKeys ?? [eventKey]
        );

    // A log line of a feed record must not hold the event or the keys it was captured with.
    [Fact]
    public void FeedAndReplayRecords_AsText_NameTheirPositionAndNoCargo()
    {
        var json = JsonElement.Parse("[\"cargo\"]");
        object[] records =
        [
            new FeedEvent(4711, "source", json, 1, json, json),
            new RetainedFeedEntry(4711, "source", "cargo", 1, "cargo", "cargo", 5),
            new ReplayedEvent<string>(4711, DateTimeOffset.UnixEpoch, "cargo"),
        ];

        Assert.All(records, record =>
        {
            Assert.Contains("4711", record.ToString());
            Assert.DoesNotContain("cargo", record.ToString());
        });
    }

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
