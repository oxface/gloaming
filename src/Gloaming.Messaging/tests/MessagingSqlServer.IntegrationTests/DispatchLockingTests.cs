using System.Data;
using System.Xml.Linq;
using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Tests.Infrastructure;
using Microsoft.Data.SqlClient;

namespace Gloaming.Messaging.SqlServer.IntegrationTests;

// The plans and the locks of the two commands of a dispatch. The dispatcher commits each command at once,
// so the test takes the commands that it sends and repeats them in transactions that stay open.
public sealed class DispatchLockingTests(SqlServerFixture sqlServer) : SqlServerProof(sqlServer)
{
    private const string Table = "billing.[outbox]]messages]";
    private const string PrimaryKey = "pk_outbox)messages";
    private const string LockTimeout = "SET LOCK_TIMEOUT 5000";

    private static readonly XNamespace Plans =
        "http://schemas.microsoft.com/sqlserver/2004/07/showplan";

    // A backlog far larger than the claim, then claims about as large as their backlog. SQL Server
    // chooses a plan by both, and a sort above the locking read would lock the whole backlog. It locks
    // a whole table from about five thousand locks of one statement.
    [Fact]
    public async Task Commands_OfEverySize_LockOnlyTheirMessagesAndReadTheQueueInOrder()
    {
        await SeedAsync(leased: 1000, pending: 7000);
        foreach (var (size, routes) in new[] { (1, 0), (10, 0), (100, 0), (1000, 0), (100, 200) })
            await AssertCommandsAsync(size, routes);

        foreach (var (pending, size) in new[] { (200, 20), (1000, 100) })
        {
            await SeedAsync(leased: 0, pending);
            await AssertCommandsAsync(size, routes: 0);
        }
    }

    private Task SeedAsync(int leased, int pending) =>
        ExecuteAsync(
            $"""
            DELETE FROM {Table};
            INSERT INTO {Table} (message_id, route_key, message_name, schema_version, payload, attempts, available_at, lease_token, lease_until)
            SELECT NEWID(), N'{Route}', N'{Route}', 1, N'7', 0, DATEADD(second, n - 9000, SYSDATETIMEOFFSET()),
                CASE WHEN n <= {leased} THEN NEWID() END, CASE WHEN n <= {leased} THEN '2999-01-01' END
            FROM (SELECT TOP ({leased
                + pending}) ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS n FROM sys.all_objects AS a CROSS JOIN sys.all_objects AS b) AS rows;
            UPDATE STATISTICS {Table} WITH FULLSCAN;
            """
        );

    // Two claims that are open at once, then the completion of the first.
    private async Task AssertCommandsAsync(int size, int routes)
    {
        var (claim, completion) = await SentAsync(size, routes);
        await using var first = await Harness.BeginAsync();
        await using var second = await Harness.BeginAsync();
        await ExecuteAsync(LockTimeout, second.Transaction);

        var (ids, plans) = await RunAsync(claim, first, Guid.NewGuid(), planned: true);
        var (others, _) = await RunAsync(claim, second, Guid.NewGuid(), planned: false);

        Assert.Equal(size, ids.Count);
        Assert.Equal(size, others.Count);
        Assert.Empty(ids.Intersect(others));
        foreach (var open in new[] { first, second })
            await AssertLocksAsync(open, (PrimaryKey, size), ("ix_pending", size));
        // With many routes SQL Server may sort the pending messages of all routes.
        if (routes == 0)
            AssertReadsInOrder(plans, size);

        var token = await TokenAsync(first, ids[0]);
        await first.CommitAsync();
        await using var completing = await Harness.BeginAsync();
        await ExecuteAsync(LockTimeout, completing.Transaction);
        completion.Parameters["ids"].Value = ids.SelectMany(id => id.ToByteArray()).ToArray();
        var (completed, _) = await RunAsync(completion, completing, token, planned: false);

        Assert.Equal(ids.Order(), completed.Order());
        await AssertLocksAsync(
            completing,
            (PrimaryKey, size),
            ("ix_pending", size),
            ("ix_dispatched", size)
        );
    }

    // The commands of one dispatch, which completes its messages.
    private async Task<(SqlCommand Claim, SqlCommand Completion)> SentAsync(int size, int routes)
    {
        var session = await Harness.OpenAsync();
        List<SqlCommand> sent = [];
        using (
            new BeforeCommand(
                command =>
                    command.Connection == session
                    && command.CommandText.Contains(
                        "gloaming_message_id",
                        StringComparison.Ordinal
                    ),
                command => sent.Add(command.Clone())
            )
        )
        {
            var dispatcher = Harness.Dispatcher(
                new RecordingPublisher(),
                options: new()
                {
                    LeaseDuration = TimeSpan.FromMinutes(1),
                    RetryDelay = TimeSpan.Zero,
                    Routes =
                        routes == 0
                            ? new OutboxRoutes.Every()
                            : new OutboxRoutes.Only([
                                .. Enumerable
                                    .Range(1, routes - 1)
                                    .Select(index => $"billing.unused.{index}"),
                                Route,
                            ]),
                }
            );
            Assert.Equal(
                new OutboxDispatchResult(size, 0, 0),
                await dispatcher.DispatchAsync(session, size, Token)
            );
        }

        Assert.Equal(2, sent.Count);
        return (sent[0], sent[1]);
    }

    // The IDs in the command's own result set, and the actual plan of each statement.
    private static async Task<(List<Guid> Ids, List<XElement> Plans)> RunAsync(
        SqlCommand command,
        StorageTransaction transaction,
        Guid token,
        bool planned
    )
    {
        command.Connection = (SqlConnection)transaction.Transaction.Connection!;
        command.Transaction = (SqlTransaction)transaction.Transaction;
        command.Parameters["token"].Value = token;
        await SetPlansAsync(planned);
        List<Guid> ids = [];
        List<XElement> plans = [];
        await using (var reader = await command.ExecuteReaderAsync(Token))
            do while (await reader.ReadAsync(Token))
                if (reader.GetName(0) == "gloaming_message_id")
                    ids.Add(reader.GetGuid(0));
                else
                    plans.Add(XElement.Parse(reader.GetString(0)));
            while (await reader.NextResultAsync(Token));

        await SetPlansAsync(false);
        return (ids, plans);

        async Task SetPlansAsync(bool on)
        {
            await using var set = command.Connection.CreateCommand();
            set.Transaction = command.Transaction;
            set.CommandText = $"SET STATISTICS XML {(on ? "ON" : "OFF")}";
            await set.ExecuteNonQueryAsync(Token);
        }
    }

    private static async Task<Guid> TokenAsync(StorageTransaction transaction, Guid id)
    {
        await using var command = transaction.Transaction.Connection!.CreateCommand();
        command.Transaction = transaction.Transaction;
        command.CommandText = $"SELECT lease_token FROM {Table} WHERE message_id = '{id}'";
        return (Guid)(await command.ExecuteScalarAsync(Token))!;
    }

    // Every row or index entry that the transaction has locked, by index, and nothing above it but the
    // intent to lock rows.
    private static async Task AssertLocksAsync(
        StorageTransaction transaction,
        params (string Index, int Keys)[] expected
    )
    {
        await using var command = transaction.Transaction.Connection!.CreateCommand();
        command.Transaction = transaction.Transaction;
        command.CommandText = $"""
            SELECT locks.resource_type, COALESCE(indexes.name, N''), COUNT(*)
            FROM sys.dm_tran_locks AS locks
            LEFT JOIN sys.partitions AS part ON part.hobt_id = locks.resource_associated_entity_id
            LEFT JOIN sys.indexes AS indexes ON indexes.object_id = part.object_id AND indexes.index_id = part.index_id
            WHERE locks.request_session_id = @@SPID AND locks.request_mode NOT IN ('IS', 'IX', 'IU')
                AND (part.object_id = OBJECT_ID('{Table}')
                    OR (locks.resource_type = 'OBJECT' AND locks.resource_associated_entity_id = OBJECT_ID('{Table}')))
            GROUP BY locks.resource_type, indexes.name
            """;
        List<string> held = [];
        await using var reader = await command.ExecuteReaderAsync(Token);
        while (await reader.ReadAsync(Token))
            held.Add($"{reader.GetString(0)} {reader.GetString(1)} {reader.GetInt32(2)}");

        Assert.Equal(
            expected.Select(keys => $"KEY {keys.Index} {keys.Keys}").Order(),
            held.Order()
        );
    }

    // The claim reads the pending index in its order and stops at its last message. It finds every
    // row by its key, and sorts no more than the messages it took.
    private static void AssertReadsInOrder(List<XElement> plans, int size)
    {
        var steps = plans.SelectMany(plan => plan.Descendants(Plans + "RelOp")).ToArray();
        var reads = steps
            .Where(step =>
                step.Attribute("PhysicalOp")!.Value.EndsWith("Seek", StringComparison.Ordinal)
                || step.Attribute("PhysicalOp")!.Value.EndsWith("Scan", StringComparison.Ordinal)
            )
            .Select(step => (Step: step, Read: step.Element(Plans + "IndexScan")))
            .Where(read =>
                read.Read?.Element(Plans + "Object")?.Attribute("Table")?.Value
                == "[outbox]]messages]"
            )
            .ToArray();

        Assert.All(reads, read =>
            Assert.EndsWith(
                "Seek",
                read.Step.Attribute("PhysicalOp")!.Value,
                StringComparison.Ordinal
            )
        );
        var (pending, order) = Assert.Single(reads, read =>
            read.Read!.Element(Plans + "Object")!.Attribute("Index")!.Value == "[ix_pending]"
        );
        Assert.True((bool)order!.Attribute("Ordered")!);
        Assert.Equal(size, Counted(pending, "ActualRows"));
        Assert.All(steps.Where(step => step.Attribute("PhysicalOp")!.Value == "Sort"), sort =>
            Assert.InRange(Counted(sort, "ActualRows"), 0, size)
        );

        static long Counted(XElement step, string count) =>
            step.Element(Plans + "RunTimeInformation")!
                .Elements()
                .Sum(thread => (long?)thread.Attribute(count) ?? 0);
    }
}
