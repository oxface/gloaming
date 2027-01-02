using System.Data.Common;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.EventSourcing.FeedBehaviour;

// Capture and bounded reads, as every database package promises them. Each database derives this
// class once; behaviour only one database has lives in that database's suite.
public abstract class FeedReadBehaviour(FeedHarness harness)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly FeedLimits Limits = new(32, 1024 * 1024);

    [Fact]
    public void SourceSelection_EmptyOrDuplicated_IsRejectedOnInstallation() =>
        Assert.All(
            new EventFeedSource[][] { [], [harness.Sources[0], harness.Sources[0]] },
            selection => Assert.Throws<ArgumentException>(() => harness.InstallSql(selection))
        );

    [Fact]
    public void SourceSelection_WithANullSource_IsRejectedOnInstallation() =>
        Assert.Throws<ArgumentException>("sources", () => harness.InstallSql([null!]));

    [Theory]
    [InlineData(63, true)]
    [InlineData(64, true)]
    [InlineData(65, false)]
    [InlineData(128, false)]
    public async Task Payload_AroundTheDepthLimitOf64Containers_IsDeliveredOnlyWithinTheLimit(
        int depth,
        bool accepted
    )
    {
        string connection = await harness.CreateAsync();
        string payload = new string('[', depth) + "1" + new string(']', depth);
        await harness.ReviewAsync(connection, "tenant", "flat", 1);
        await harness.ReviewAsync(connection, "tenant", "deep", 1, payload);

        if (!accepted)
        {
            // The deep event is the last one, at the head that a page of the event before it reports.
            var first = await harness.ReadAsync(connection, harness.Start, new(1, 1024 * 1024));
            var refused = await Assert.ThrowsAsync<InvalidDataException>(() =>
                harness.ReadAsync(connection, harness.Start, Limits)
            );
            Assert.IsAssignableFrom<JsonException>(refused.InnerException);
            Assert.Contains(
                $"position {first.ObservedHead} in reviews, stream version 1,",
                refused.Message,
                StringComparison.Ordinal
            );
            Assert.DoesNotContain("tenant", refused.Message, StringComparison.Ordinal);
            return;
        }

        var page = await harness.ReadAsync(connection, harness.Start, Limits);
        Assert.Equal(2, page.Events.Count);
        var retained = page.Events[1].Envelope.GetProperty("payload");
        for (int index = 0; index < depth; index++)
            retained = Assert.Single(retained.EnumerateArray());

        Assert.Equal(1, retained.GetInt32());
        Assert.False(page.HasMore);
        Assert.Empty((await harness.ReadAsync(connection, page.Next, Limits)).Events);
    }

    // The envelope holds exactly the declared columns, each rendered by its declared type: the
    // same JSON values on every database, whatever form the consumer's writer stored.
    [Fact]
    public async Task Envelope_WithEachColumnType_HoldsOnlyTheDeclaredColumnsInCanonicalForm()
    {
        var id = Guid.Parse("0a1b2c3d-4e5f-4a6b-8c7d-9e0fa1b2c3d4");
        var stream = Guid.Parse("f0e1d2c3-b4a5-4968-8776-655443322110");
        string connection = await harness.CreateAsync(install: false);
        // A column the source does not declare, with a value in every row.
        await harness.SqlAsync(
            connection,
            $"ALTER TABLE {harness.Table("ledger")} ADD COLUMN note text NOT NULL DEFAULT 'undeclared'"
        );
        // Version 1 is in the table before the installation, which copies it; version 2 is captured.
        await harness.LedgerAsync(connection, 1, 5, stream: stream);
        await harness.InstallAsync(connection);
        await using (var session = await harness.OpenAsync(connection))
        await using (var transaction = await session.BeginTransactionAsync(Token))
        {
            await harness.LedgerAsync(transaction, 2, 10, stream: stream, id: id);
            await transaction.CommitAsync(Token);
        }

        var events = (await harness.ReadAsync(connection, harness.Start, Limits)).Events;
        Assert.Equal([1L, 2L], events.Select(captured => captured.Version));
        Assert.All(events, captured =>
            Assert.Equal(
                ["id", "name", "payload", "recorded_at", "schema", "stream_id", "version"],
                captured
                    .Envelope.EnumerateObject()
                    .Select(member => member.Name)
                    .Order(StringComparer.Ordinal)
            )
        );
        var item = events[1];
        Assert.Equal(
            "0a1b2c3d-4e5f-4a6b-8c7d-9e0fa1b2c3d4",
            item.Envelope.GetProperty("id").GetString()
        );
        Assert.Equal(
            "f0e1d2c3-b4a5-4968-8776-655443322110",
            item.Envelope.GetProperty("stream_id").GetString()
        );
        Assert.Equal(JsonValueKind.Number, item.Envelope.GetProperty("version").ValueKind);
        Assert.Equal(2, item.Envelope.GetProperty("version").GetInt64());
        Assert.Equal("ledger.adjusted", item.Envelope.GetProperty("name").GetString());
        Assert.Equal(1, item.Envelope.GetProperty("schema").GetInt32());
        Assert.Equal(
            "2026-12-20T01:02:03.123456Z",
            item.Envelope.GetProperty("recorded_at").GetString()
        );
        Assert.True(
            JsonElement.DeepEquals(
                JsonElement.Parse("""{"amount":10}"""),
                item.Envelope.GetProperty("payload")
            )
        );
        Assert.Equal(
            ["f0e1d2c3-b4a5-4968-8776-655443322110"],
            item.StreamKey.EnumerateArray().Select(key => key.GetString())
        );
        Assert.Equal(
            ["0a1b2c3d-4e5f-4a6b-8c7d-9e0fa1b2c3d4"],
            item.EventKey.EnumerateArray().Select(key => key.GetString())
        );
    }

    [Fact]
    public async Task BaselineAndMultiSourceTransaction_WhenRead_ArriveCompleteAndInStreamOrder()
    {
        string connection = await harness.CreateAsync(install: false);
        await harness.LedgerAsync(connection, 1, 10);
        await harness.InstallAsync(connection);
        await using (var session = await harness.OpenAsync(connection))
        await using (var transaction = await session.BeginTransactionAsync(Token))
        {
            await harness.LedgerAsync(transaction, 2, 5);
            await harness.ReviewAsync(transaction, "Tenant", "same", 1);
            await harness.LedgerAsync(transaction, 3, 7);
            await harness.ReviewAsync(transaction, "tenant", "same", 1);
            await transaction.CommitAsync(Token);
        }

        var page = await harness.ReadAsync(connection, harness.Start, Limits);
        Assert.Equal(
            [1L, 2L, 3L],
            page.Events.Where(x => x.Source == "ledger").Select(x => x.Version)
        );
        Assert.Equal(
            ["Tenant", "tenant"],
            page.Events.Where(x => x.Source == "reviews").Select(x => x.StreamKey[0].GetString())
        );
        Assert.Equal(5, page.Events.Count);
        Assert.Equal(1, page.Events[0].Position);
        Assert.Equal(
            page.Events.Select(x => x.Position).Order(),
            page.Events.Select(x => x.Position)
        );
        Assert.Equal(
            10,
            page.Events[0].Envelope.GetProperty("payload").GetProperty("amount").GetInt32()
        );
        Assert.False(page.HasMore);
        Assert.Empty(
            (await harness.ReadAsync(connection, FeedCursor.Parse(page.Next.Value), Limits)).Events
        );
    }

    [Fact]
    public async Task Capture_AfterSavepointRollbacks_KeepsOnlyTheRemainingRowsAndTheirHead()
    {
        string connection = await harness.CreateAsync();
        await using (var session = await harness.OpenAsync(connection))
        await using (var transaction = await session.BeginTransactionAsync(Token))
        {
            await transaction.SaveAsync("before", Token);
            await harness.LedgerAsync(transaction, 1, 999);
            await transaction.RollbackAsync("before", Token);
            await harness.LedgerAsync(transaction, 1, 10);
            await transaction.SaveAsync("after", Token);
            await harness.LedgerAsync(transaction, 2, 999);
            await transaction.RollbackAsync("after", Token);
            await harness.LedgerAsync(transaction, 2, 5);
            await transaction.CommitAsync(Token);
        }

        var page = await harness.ReadAsync(connection, harness.Start, Limits);
        Assert.Equal(
            [10, 5],
            page.Events.Select(x =>
                x.Envelope.GetProperty("payload").GetProperty("amount").GetInt32()
            )
        );
        // The head moved past the rolled-back captures only where their rows remain.
        Assert.Equal(page.Events[^1].Position, page.ObservedHead);
        Assert.InRange(page.ObservedHead, 2, 3);
    }

    [Fact]
    public async Task PagedRead_AcrossPages_ResumesInOrderAndRejectsAnOversizedEventOrForeignCursor()
    {
        string connection = await harness.CreateAsync();
        await using (var session = await harness.OpenAsync(connection))
        await using (var transaction = await session.BeginTransactionAsync(Token))
        {
            for (int version = 1; version <= 5; version++)
                await harness.LedgerAsync(transaction, version, version);

            await transaction.CommitAsync(Token);
        }

        var cursor = harness.Start;
        var tooLarge = await Assert.ThrowsAsync<FeedEventTooLargeException>(() =>
            harness.ReadAsync(connection, cursor, new(2, 1))
        );
        Assert.Equal("ledger", tooLarge.SourceName);
        var observed = new List<long>();
        FeedPage page;
        do
        {
            page = await harness.ReadAsync(
                connection,
                FeedCursor.Parse(cursor.Value),
                new(2, 1024 * 1024)
            );
            Assert.InRange(page.Events.Count, 1, 2);
            observed.AddRange(page.Events.Select(x => x.Version));
            cursor = page.Next;
        } while (page.HasMore);

        Assert.Equal([1L, 2L, 3L, 4L, 5L], observed);
        Assert.Empty((await harness.ReadAsync(connection, cursor, Limits)).Events);
        await Assert.ThrowsAsync<ArgumentException>(() =>
            harness.ReadAsync(connection, FeedCursor.Start(Guid.NewGuid()), Limits)
        );
    }

    // Pages of one event resume inside the baseline and inside multi-source transactions, with
    // later commits arriving between reads. They deliver the same sequence as one page holding
    // everything.
    [Fact]
    public async Task DeliveredSequence_WithOneEventPagesAndCommitsBetweenReads_EqualsOneFullRead()
    {
        var a = Guid.Parse("00000000-0000-0000-0000-0000000000a1");
        var b = Guid.Parse("00000000-0000-0000-0000-0000000000b1");
        string connection = await harness.CreateAsync(install: false);
        await harness.LedgerAsync(connection, 1, 1, stream: b);
        await harness.LedgerAsync(connection, 1, 1, stream: a);
        await harness.LedgerAsync(connection, 2, 1, stream: a);
        await harness.ReviewAsync(connection, "tenant", "r1", 1);
        await harness.ReviewAsync(connection, "Tenant", "r1", 1);
        await harness.InstallAsync(connection);
        await TransactionAsync(async transaction =>
        {
            await harness.ReviewAsync(transaction, "tenant", "r1", 2);
            await harness.LedgerAsync(transaction, 2, 1, stream: b);
            await harness.ReviewAsync(transaction, "Tenant", "r2", 1);
            await harness.LedgerAsync(transaction, 3, 1, stream: a);
        });

        var paged = new List<string>();
        var cursor = harness.Start;
        FeedPage page;
        for (int turn = 0; ; turn++)
        {
            if (turn == 3)
                await harness.LedgerAsync(connection, 4, 1, stream: a);
            else if (turn == 7)
                await TransactionAsync(async transaction =>
                {
                    await harness.ReviewAsync(transaction, "tenant", "r1", 3);
                    await harness.LedgerAsync(transaction, 3, 1, stream: b);
                });

            page = await harness.ReadAsync(connection, cursor, new(1, 1024 * 1024));
            if (page.Events.Count == 0 && turn > 7)
                break;

            Assert.InRange(page.Events.Count, 0, 1);
            paged.AddRange(page.Events.Select(Trace));
            cursor = page.Next;
        }

        page = await harness.ReadAsync(connection, harness.Start, new(4096, 1024 * 1024));
        Assert.False(page.HasMore);
        Assert.Equal(12, paged.Count);
        Assert.Equal(page.Events.Select(Trace), paged);

        async Task TransactionAsync(Func<DbTransaction, Task> write)
        {
            await using var session = await harness.OpenAsync(connection);
            await using var transaction = await session.BeginTransactionAsync(Token);
            await write(transaction);
            await transaction.CommitAsync(Token);
        }
    }

    // A gap, and a stream that does not start at version 1. The source's own unique key already
    // refuses a repeated version.
    [Theory]
    [InlineData("gap", 3)]
    [InlineData("first version", 2)]
    public async Task StreamVersion_ThatSkipsOne_IsRefusedAndNotStored(string skipped, long version)
    {
        string connection = await harness.CreateAsync();
        await harness.LedgerAsync(connection, 1, 10);

        await AssertRefusedAsync(() =>
            harness.LedgerAsync(
                connection,
                version,
                5,
                stream: skipped == "gap" ? null : Guid.NewGuid()
            )
        );

        Assert.Equal(1, await harness.CountAsync(connection, harness.Table("ledger")));
        await harness.LedgerAsync(connection, 2, 5);
        var page = await harness.ReadAsync(connection, harness.Start, Limits);
        Assert.Equal([1L, 2L], page.Events.Select(x => x.Version));
        Assert.Equal([2L, 3L], page.Events.Select(x => x.Position));
    }

    // The feed lets no gap in, so the test makes one in the feed's own rows, which then hold the
    // versions 2 and 4.
    [Fact]
    public async Task StreamVersion_ThatFillsAGapLate_IsRefusedWhileTheNextOneIsCaptured()
    {
        string connection = await harness.CreateAsync();
        await harness.LedgerAsync(connection, 1, 10);
        await harness.LedgerAsync(connection, 2, 10);
        await SetVersionAsync(connection, 2, 4);
        await SetVersionAsync(connection, 1, 2);

        await AssertRefusedAsync(() => harness.LedgerAsync(connection, 3, 5));

        await harness.LedgerAsync(connection, 5, 5);
        var page = await harness.ReadAsync(connection, harness.Start, Limits);
        Assert.Equal([2L, 4L, 5L], page.Events.Select(x => x.Version));
    }

    [Fact]
    public async Task HighestBigintVersion_AfterTheOneBeforeIt_IsCaptured()
    {
        string connection = await harness.CreateAsync();
        await harness.LedgerAsync(connection, 1, 10);
        await SetVersionAsync(connection, 1, long.MaxValue - 1);

        await harness.LedgerAsync(connection, long.MaxValue, 5);
        await AssertRefusedAsync(() => harness.LedgerAsync(connection, 2, 5));

        var page = await harness.ReadAsync(connection, harness.Start, Limits);
        Assert.Equal([long.MaxValue - 1, long.MaxValue], page.Events.Select(x => x.Version));
    }

    private Task SetVersionAsync(string connection, long version, long changed) =>
        harness.SqlAsync(
            connection,
            $"UPDATE {harness.FeedTable("feed_entries")} SET version = {changed} WHERE version = {version}"
        );

    [Fact]
    public async Task OneStatement_WithSeveralEventsOfAStream_IsCapturedOrRefusedAsAWhole()
    {
        string connection = await harness.CreateAsync();

        await harness.SqlAsync(connection, Insert(1, 2, 3));
        await AssertRefusedAsync(() => harness.SqlAsync(connection, Insert(4, 6)));
        await harness.SqlAsync(connection, Insert(4, 5));

        var page = await harness.ReadAsync(connection, harness.Start, Limits);
        Assert.Equal([1L, 2L, 3L, 4L, 5L], page.Events.Select(x => x.Version));
        Assert.Equal(5, await harness.CountAsync(connection, harness.Table("reviews")));

        string Insert(params int[] versions) =>
            $"INSERT INTO {harness.Table("reviews")} VALUES"
            + string.Join(
                ", ",
                versions.Select(version =>
                    $"('tenant', '{Guid.NewGuid()}', 'r1', {version}, 'review.contributed', 1, '{{}}')"
                )
            );
    }

    // EF orders one save's inserts into a table by primary key. The event store assigns its
    // version 7 ids in version order, so an append of many events in one millisecond reaches the
    // capture trigger in version order, in a new stream and in one that has events.
    [Fact]
    public async Task ManyEventAppend_InOneSave_IsCapturedInVersionOrder()
    {
        string connection = await JournalStore.CreateAsync(harness);
        var id = Guid.NewGuid();

        await JournalStore.AppendAsync(harness, connection, id, Amounts(1, 20));
        await JournalStore.AppendAsync(harness, connection, id, Amounts(21, 40));

        var page = await harness.ReadAsync(connection, harness.Start, new(64, 1024 * 1024));
        Assert.Equal(
            Enumerable.Range(1, 60).Select(x => ((long)x, x)),
            page.Events.Select(x => (x.Version, x.Envelope.GetProperty("payload").GetInt32()))
        );
        Assert.All(page.Events, item => Assert.Equal(id, item.StreamKey[0].GetGuid()));

        static IEnumerable<object> Amounts(int first, int count) =>
            Enumerable
                .Range(first, count)
                .Select(amount => (object)JsonSerializer.SerializeToElement(amount));
    }

    // EF writes an event after the others when it refers to a row that the same save adds. An
    // application that saves that row first keeps the order on every database.
    [Fact]
    public async Task Append_WhoseEventRefersToARowSavedFirst_IsCapturedInVersionOrder()
    {
        string connection = await JournalStore.CreateAsync(harness);
        var id = Guid.NewGuid();
        var fact = JsonSerializer.SerializeToElement(1);
        await JournalStore.AppendAsync(harness, connection, id, [fact]);

        await JournalStore.AppendAsync(
            harness,
            connection,
            id,
            ["proof.added", fact],
            new() { Name = "proof.added" },
            savedFirst: true
        );

        var page = await harness.ReadAsync(connection, harness.Start, Limits);
        Assert.Equal(
            [(1L, "proof.sized"), (2L, "proof.added"), (3L, "proof.sized")],
            page.Events.Select(x => (x.Version, x.Envelope.GetProperty("event_name").GetString()!))
        );
    }

    private async Task AssertRefusedAsync(Func<Task> write)
    {
        var refused = await Assert.ThrowsAnyAsync<DbException>(write);
        Assert.True(harness.IsFeedRefusal(refused), refused.ToString());
    }

    private static string Trace(FeedEvent item) =>
        string.Join(
            ' ',
            item.Position,
            item.Source,
            string.Join(',', item.StreamKey.EnumerateArray().Select(key => key.GetString())),
            item.Version
        );

    // The byte budget counts each envelope's stored JSON text in UTF-8.
    [Fact]
    public async Task PageByteLimit_WithMultibyteText_CountsStoredUtf8Bytes()
    {
        string connection = await harness.CreateAsync();
        // 'é' is two UTF-8 bytes.
        string payload = $$"""{"note":"{{new string('é', 100)}}"}""";
        for (int version = 1; version <= 2; version++)
            await harness.ReviewAsync(connection, "tenant", "text", version, payload);

        var utf8 = new List<long>();
        await using (var session = await harness.OpenAsync(connection))
        await using (var query = session.CreateCommand())
        {
            query.CommandText =
                $"SELECT CAST(envelope AS text), envelope_bytes FROM {harness.FeedTable("feed_entries")} ORDER BY position";
            await using var reader = await query.ExecuteReaderAsync(Token);
            while (await reader.ReadAsync(Token))
            {
                utf8.Add(Encoding.UTF8.GetByteCount(reader.GetString(0)));
                Assert.Equal(utf8[^1], reader.GetInt64(1));
            }
        }

        Assert.Equal(2, utf8.Count);
        var start = harness.Start;
        var tooLarge = await Assert.ThrowsAsync<FeedEventTooLargeException>(() =>
            harness.ReadAsync(connection, start, new(32, utf8[0] - 1))
        );
        Assert.Equal(utf8[0], tooLarge.Bytes);
        var bounded = await harness.ReadAsync(connection, start, new(32, utf8[0] + utf8[1] - 1));
        Assert.Equal([1L], bounded.Events.Select(x => x.Version));
        Assert.True(bounded.HasMore);
        var complete = await harness.ReadAsync(connection, start, new(32, utf8[0] + utf8[1]));
        Assert.Equal([1L, 2L], complete.Events.Select(x => x.Version));
        Assert.False(complete.HasMore);
        Assert.Equal(
            new string('é', 100),
            complete.Events[1].Envelope.GetProperty("payload").GetProperty("note").GetString()
        );
    }

    [Theory]
    [InlineData("UPDATE {0} SET schema = 2")]
    [InlineData("DELETE FROM {0}")]
    public async Task RetainedSourceRow_OnUpdateOrDelete_IsRejected(string sql)
    {
        string connection = await harness.CreateAsync();
        await harness.LedgerAsync(connection, 1, 10);
        await Assert.ThrowsAnyAsync<DbException>(() =>
            harness.SqlAsync(
                connection,
                string.Format(
                    System.Globalization.CultureInfo.InvariantCulture,
                    sql,
                    harness.Table("ledger")
                )
            )
        );
        Assert.Equal(1, await harness.CountAsync(connection, harness.Table("ledger")));
    }

    // A read on the caller's transaction sees the committed head in that transaction's snapshot;
    // a transaction of another connection is refused.
    [Fact]
    public async Task CallerTransaction_OnARead_IsAcceptedOnlyWithItsOwnConnection()
    {
        string connection = await harness.CreateAsync();
        await harness.LedgerAsync(connection, 1, 10);
        await using var session = await harness.OpenAsync(connection);
        await using var other = await harness.OpenAsync(connection);
        await using (var transaction = await session.BeginTransactionAsync(Token))
        {
            var page = await harness.Feed.ReadAsync(
                session,
                transaction,
                harness.Start,
                Limits,
                Token
            );
            Assert.Equal([1L], page.Events.Select(x => x.Version));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                harness.Feed.ReadAsync(other, transaction, harness.Start, Limits, Token)
            );
        }
    }

    [Fact]
    public async Task Cursor_ForLargeEscapedKeys_IsRestoredAndResumes()
    {
        string connection = await harness.CreateAsync(install: false);
        await harness.SqlAsync(
            connection,
            $"CREATE TABLE {harness.Table("large")}(id text NOT NULL PRIMARY KEY, stream text NOT NULL, version bigint NOT NULL)"
        );
        await harness.InstallAsync(
            connection,
            [
                new EventFeedSource(
                    "large",
                    harness.SourceSchema,
                    "large",
                    [
                        new("id", EventFeedColumnType.Text),
                        new("stream", EventFeedColumnType.Text),
                        new("version", EventFeedColumnType.WholeNumber),
                    ],
                    ["stream"],
                    "version",
                    ["id"]
                ),
            ]
        );
        await using (var session = await harness.OpenAsync(connection))
        await using (var transaction = await session.BeginTransactionAsync(Token))
        {
            foreach (var (id, version) in new[] { ('<', 1L), ('>', 2L) })
            {
                await using var insert = session.CreateCommand();
                insert.Transaction = transaction;
                insert.CommandText =
                    $"INSERT INTO {harness.Table("large")} VALUES(@id, @stream, @version)";
                FeedHarness.Parameter(insert, "id", new string(id, 500));
                FeedHarness.Parameter(insert, "stream", new string('<', 500));
                FeedHarness.Parameter(insert, "version", version);
                await insert.ExecuteNonQueryAsync(Token);
            }

            await transaction.CommitAsync(Token);
        }

        var first = await harness.ReadAsync(connection, harness.Start, new(1, 1024 * 1024));
        Assert.True(first.HasMore);
        Assert.True(first.Next.Value.Length > 8192);
        var second = await harness.ReadAsync(
            connection,
            FeedCursor.Parse(first.Next.Value),
            Limits
        );
        Assert.Equal(2, Assert.Single(second.Events).Version);
        Assert.False(second.HasMore);
    }

    // A store whose budget admits an event of more than 16 MiB does not strand its projections: a
    // read whose byte limit is too small names the size it needs, and one with that limit returns
    // the event.
    [Fact]
    public async Task Event_WithAnEnvelopeAbove16MiB_IsReturnedByAReadWhoseLimitCoversIt()
    {
        const int bytes = JournalStore.MaxPayloadBytes;
        string connection = await JournalStore.CreateAsync(harness);
        // The JSON string is exactly the budget with its two quotes, so its envelope is larger.
        await JournalStore.AppendAsync(
            harness,
            connection,
            Guid.NewGuid(),
            [JsonSerializer.SerializeToElement(new string('x', bytes - 2))]
        );

        var tooLarge = await Assert.ThrowsAsync<FeedEventTooLargeException>(() =>
            harness.ReadAsync(connection, harness.Start, new(1, bytes))
        );
        Assert.True(tooLarge.Bytes > bytes);

        var page = await harness.ReadAsync(connection, harness.Start, new(1, tooLarge.Bytes));
        Assert.Equal(
            bytes - 2,
            Assert.Single(page.Events).Envelope.GetProperty("payload").GetString()!.Length
        );
        Assert.False(page.HasMore);
    }
}
