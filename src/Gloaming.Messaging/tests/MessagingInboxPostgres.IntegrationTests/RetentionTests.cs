using Gloaming.Messaging.Postgres;
using Gloaming.Messaging.TestSupport;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using static Gloaming.Messaging.InboxPostgres.IntegrationTests.InboxProof;
using IsolationLevel = System.Data.IsolationLevel;

namespace Gloaming.Messaging.InboxPostgres.IntegrationTests;

public sealed partial class RetentionTests(PostgreSqlFixture postgres)
{
    private static readonly DateTimeOffset Cutoff = new(2020, 1, 2, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task InboxRedrive_WithTheDeletedReceiptsId_IsNotAppliedToTheRecreatedReceipt()
    {
        string connection = await DatabaseAsync(postgres);
        var scenario = new HandlerScenario
        {
            OnHandle = (_, _, _) => throw new IOException("requires repair"),
        };
        var services = Services(connection, scenario);
        services.AddSingleton(
            new FailureScenario { Decide = _ => new FailureDecision.DeadLetter("review") }
        );
        services.AddInboxFailurePolicy<InboxConsumer, ScenarioPolicy>();
        services.AddPostgresInboxDeadLetters<InboxConsumer>(Inbox);
        await using var provider = services.BuildServiceProvider();
        var message = Message();
        await ReceiveAsync(provider, message);
        Assert.Equal(InboxProcessingResult.FailureRecorded, await ProcessAsync(provider));
        await using var scope = provider.CreateAsyncScope();
        var letters = scope.ServiceProvider.InboxDeadLetters<InboxConsumer>();
        var original = (await letters.GetAsync("render", "exports", message.MessageId, Token))!;
        Assert.Equal(
            DeadLetterRedriveResult.Redriven,
            await letters.RedriveAsync(
                "render",
                "exports",
                message.MessageId,
                original.ReceiptId,
                original.Revision,
                Token
            )
        );
        scenario.OnHandle = null;
        Assert.Equal(InboxProcessingResult.Processed, await ProcessAsync(provider));
        await SqlAsync(connection, "UPDATE receiver.inbox SET processed_at = '2020-01-01Z'");
        await using var maintenance = Context(connection);
        Assert.Equal(
            1,
            await maintenance.DeleteProcessedAsync("render", "exports", Cutoff, 1, Token)
        );
        Assert.Equal(InboxReceiveResult.Queued, await ReceiveAsync(provider, message));
        scenario.OnHandle = (_, _, _) =>
            throw new IOException("later receipt requires a new decision");
        Assert.Equal(InboxProcessingResult.FailureRecorded, await ProcessAsync(provider));
        var recreated = (await letters.GetAsync("render", "exports", message.MessageId, Token))!;
        Assert.Equal(original.Revision, recreated.Revision);
        Assert.NotEqual(original.ReceiptId, recreated.ReceiptId);
        Assert.NotEqual(Guid.Empty, recreated.ReceiptId);
        Assert.Equal(
            DeadLetterRedriveResult.NotApplied,
            await letters.RedriveAsync(
                "render",
                "exports",
                message.MessageId,
                original.ReceiptId,
                original.Revision,
                Token
            )
        );
        Assert.Equal(
            DeadLetterRedriveResult.Redriven,
            await letters.RedriveAsync(
                "render",
                "exports",
                message.MessageId,
                recreated.ReceiptId,
                recreated.Revision,
                Token
            )
        );
        Assert.Equal(
            DeadLetterRedriveResult.NotApplied,
            await letters.RedriveAsync(
                "render",
                "exports",
                message.MessageId,
                recreated.ReceiptId,
                recreated.Revision,
                Token
            )
        );
        await using var fresh = Context(connection);
        var row = await fresh.Set<InboxRow>().SingleAsync(Token);
        Assert.Equal(recreated.ReceiptId, row.ReceiptId);
        Assert.Equal(1, row.FailureCount);
        Assert.Equal(1, row.RedriveCount);
        Assert.Equal(0, row.FailuresSinceRedrive);
    }

    // The batch filters one lane by processing time and takes the oldest receipts first.
    // The inbox DDL creates the partial index that can serve exactly that, so an index
    // scan returns those receipts in order and can stop at the batch limit.
    [Fact]
    public async Task RetentionCandidateScan_OfOneLane_UsesTheProcessedPartialIndex()
    {
        string connection = await DatabaseAsync(postgres);
        await SqlAsync(
            connection,
            """
            INSERT INTO receiver.inbox (subscription_key, producer_key, message_id, message_name, schema_version, payload, processed_at)
            SELECT 'render', CASE WHEN g % 2 = 0 THEN 'exports' ELSE 'other' END, gen_random_uuid(), 'exports.render', 2,
                '{}'::jsonb, timestamptz '2020-01-01Z' - g * interval '1 second'
            FROM generate_series(1, 2000) AS g;
            ANALYZE receiver.inbox;
            """
        );
        using var statements = new PostgresStatements(connection);
        await using (var database = Context(connection))
            Assert.Equal(
                1,
                await database.DeleteProcessedAsync("render", "exports", Cutoff, 1, Token)
            );

        var plan = await PostgresStatements.PlanAsync(
            connection,
            statements.Sent("DELETE FROM"),
            new Dictionary<string, object>
            {
                ["subscription"] = "render",
                ["producer"] = "exports",
                ["cutoff"] = Cutoff,
                ["batch"] = 10,
            },
            Token
        );
        // The DELETE then joins its candidates by primary key; only the candidate scan bounds
        // the processing time.
        var scan = Assert.Single(plan, node =>
            node.IndexCondition?.Contains("processed_at <", StringComparison.Ordinal) == true
        );
        Assert.EndsWith(
            "ON receiver.inbox USING btree (subscription_key, producer_key, processed_at, message_id) WHERE ((processed_at IS NOT NULL) AND (dead_lettered_at IS NULL))",
            scan.IndexDefinition
        );
    }

    [Fact(Timeout = 60_000)]
    public async Task Intake_ReceiptDeletedBeforeComparison_QueuesTheDeliveryAgain()
    {
        var token = TestContext.Current.CancellationToken;
        string connection = await DatabaseAsync(postgres);
        var message = Message();
        await using (var initial = Provider(connection))
        {
            await ReceiveAsync(initial, message);
            Assert.Equal(InboxProcessingResult.Processed, await ProcessAsync(initial));
        }

        await using var gate = new NpgsqlConnection(connection);
        await gate.OpenAsync(token);
        await using (
            var install = new NpgsqlCommand(
                """
                SELECT pg_advisory_lock(282001);
                CREATE FUNCTION receiver.pause_intake() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    IF current_setting('application_name') = 'intake-delete-gap' THEN
                        PERFORM pg_advisory_xact_lock(282001);
                    END IF;
                    RETURN NULL;
                END; $$;
                CREATE TRIGGER pause_intake AFTER INSERT ON receiver.inbox
                    FOR EACH STATEMENT EXECUTE FUNCTION receiver.pause_intake();
                """,
                gate
            )
        )
            await install.ExecuteNonQueryAsync(Token);

        string named = new NpgsqlConnectionStringBuilder(connection)
        {
            ApplicationName = "intake-delete-gap",
        }.ConnectionString;
        await using var contender = Provider(named);
        var arrival = ReceiveAsync(contender, message);
        try
        {
            await PostgreSqlSessions.WaitForBlockedAsync(
                connection,
                applicationName: "intake-delete-gap",
                waitEvent: "advisory",
                cancellationToken: Token
            );
            await SqlAsync(connection, "DELETE FROM receiver.inbox WHERE processed_at IS NOT NULL");
        }
        finally
        {
            await using var release = new NpgsqlCommand("SELECT pg_advisory_unlock(282001)", gate);
            await release.ExecuteNonQueryAsync(Token);
        }

        Assert.Equal(
            InboxReceiveResult.Queued,
            await arrival.WaitAsync(TimeSpan.FromSeconds(10), Token)
        );
        await using var fresh = Context(connection);
        Assert.Null((await fresh.Set<InboxRow>().SingleAsync(Token)).ProcessedAt);
        Assert.Single(await fresh.Set<HandledItem>().ToArrayAsync(Token));
    }
}
