using System.Data.Common;
using Gloaming.EventSourcing.EntityFrameworkCore;

namespace Gloaming.EventSourcing.FeedBehaviour;

// What the installation requires of a source table and of the rows it already has.
public abstract class FeedSourceBehaviour(FeedHarness harness)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // Each names one way in which a source does not fit its declaration.
    public static TheoryData<string> UnsupportedSources =>
        [
            "view",
            "missing column",
            "column of another type",
            "nullable key",
            "event key in another order",
            "event key without a primary key column",
            "history that starts at version 2",
            "oversized key",
        ];

    [Theory]
    [MemberData(nameof(UnsupportedSources))]
    public async Task Source_WithAnUnsupportedShapeOrHistory_IsRejectedOnInstallationLeavingNoFeed(
        string unsupported
    )
    {
        string connection = await harness.CreateAsync(install: false);
        var (ledger, reviews) = (harness.Sources[0], harness.Sources[1]);
        string table = harness.Table("ledger");
        switch (unsupported)
        {
            case "view":
                await harness.SqlAsync(connection, $"ALTER TABLE {table} RENAME TO ledger_rows");
                await harness.SqlAsync(
                    connection,
                    $"CREATE VIEW {table} AS SELECT * FROM {harness.Table("ledger_rows")}"
                );
                break;
            case "missing column":
                await harness.SqlAsync(
                    connection,
                    $"ALTER TABLE {table} RENAME COLUMN payload TO body"
                );
                break;
            case "column of another type":
                ledger = Redeclare(
                    ledger,
                    columns:
                    [
                        .. ledger.Columns.Where(column => column.Name != "name"),
                        new("name", EventFeedColumnType.WholeNumber),
                    ]
                );
                break;
            case "nullable key":
                await harness.SqlAsync(connection, $"ALTER TABLE {table} ADD COLUMN owner text");
                ledger = Redeclare(
                    ledger,
                    columns: [.. ledger.Columns, new("owner", EventFeedColumnType.Text)],
                    streamKey: ["stream_id", "owner"]
                );
                break;
            case "event key in another order":
                reviews = Redeclare(reviews, eventKey: ["id", "tenant"]);
                break;
            case "event key without a primary key column":
                reviews = Redeclare(reviews, eventKey: ["tenant"]);
                break;
            case "history that starts at version 2":
                await harness.LedgerAsync(connection, 2, 10);
                break;
            default:
                // The rendered stream key adds the tenant and the array to the review's 505 bytes,
                // so on every database it has more than the 512 that a key can have.
                await harness.ReviewAsync(connection, "a", new string('b', 505), 1);
                break;
        }

        var refused = await Assert.ThrowsAnyAsync<DbException>(() =>
            harness.InstallAsync(connection, [ledger, reviews])
        );

        Assert.True(harness.IsFeedRefusal(refused), refused.ToString());
        await Assert.ThrowsAnyAsync<DbException>(() =>
            harness.CountAsync(connection, harness.FeedTable("feed_head"))
        );
    }

    private static EventFeedSource Redeclare(
        EventFeedSource source,
        IReadOnlyList<EventFeedColumn>? columns = null,
        IReadOnlyList<string>? streamKey = null,
        IReadOnlyList<string>? eventKey = null
    ) =>
        new(
            source.Name,
            source.Schema,
            source.Table,
            columns ?? source.Columns,
            streamKey ?? source.StreamKeyColumns,
            source.VersionColumn,
            eventKey ?? source.EventKeyColumns
        );
}
