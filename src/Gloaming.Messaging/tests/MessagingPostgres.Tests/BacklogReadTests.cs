using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Messaging.TestSupport;
using Gloaming.Tests.Infrastructure;
using Npgsql;

namespace Gloaming.Messaging.Postgres.Tests;

// The plan of the due-intent backlog read, and the rights that the inbox and due-intent reads need.
public sealed class BacklogReadTests(PostgreSqlFixture postgres) : DueIntentSuite<BillingStore>
{
    // The read counts every scope's pending occurrences, those of the far future too, so it reads
    // the partial index whole. While they are few, it must not read the closed ones, which retention
    // keeps. With many, PostgreSQL can choose to scan the table.
    [Fact]
    public async Task DueIntentBacklogRead_OverAClosedHistory_ReadsOnlyThePendingIndex()
    {
        await using var harness = await PostgresScheduling.CreateAsync<BillingStore>(postgres);
        await harness.ExecuteAsync(
            $$"""
            INSERT INTO {{harness.DueIntentTable}} (scope_key, schedule_id, occurrence_id, due_at, state, closed_at, message_id, route_key, message_name, schema_version, payload)
            SELECT 'scope-' || g % 10, gen_random_uuid(), gen_random_uuid(), timestamptz '2020-01-01Z',
                CASE WHEN g > 200 THEN 2 ELSE 1 END, CASE WHEN g > 200 THEN clock_timestamp() END,
                gen_random_uuid(), 'route', 'name', 1, '{}'::jsonb
            FROM generate_series(1, 20000) AS g;
            ANALYZE {{harness.DueIntentTable}};
            """
        );
        string connection = Connection(harness);
        using var statements = new PostgresStatements(connection);
        var backlog = await harness.CommitAsync(transaction => harness.BacklogAsync(transaction));
        Assert.Equal(10, backlog.Scopes.Count);
        Assert.All(backlog.Scopes, scope => Assert.Equal((20L, 20L), (scope.Pending, scope.Late)));

        string statement = statements.Sent("statement_timestamp()");
        // It returns another time at each reference.
        Assert.DoesNotContain("clock_timestamp()", statement, StringComparison.Ordinal);
        var plan = await PostgresStatements.PlanAsync(
            connection,
            statement,
            new Dictionary<string, object>(),
            Token
        );
        Assert.DoesNotContain(plan, node => node.Type == "Seq Scan");
        var scan = Assert.Single(plan, node => node.Index is not null);
        Assert.EndsWith(
            "ON billing.due_intents USING btree (scope_key, due_at, schedule_id, occurrence_id) WHERE (state = 1)",
            scan.IndexDefinition
        );
        Assert.Equal(200, scan.Rows);
        Assert.Equal(0, scan.RowsRemovedByFilter);
    }

    // Exactly the columns that the guides name. Row security hides the other tenant's rows, and with
    // them its subscription and scope.
    [Fact]
    public async Task BacklogRole_WithGrantsOnTheReadsColumns_CountsOnlyTheRowsItsPolicyAdmits()
    {
        await using var harness = await PostgresScheduling.CreateAsync<BillingStore>(postgres);
        foreach (string tenant in new[] { "alpha", "beta" })
        {
            await harness.CommitAsync(async transaction =>
            {
                await harness.Storage.Inbox.ReceiveAsync(
                    transaction,
                    tenant,
                    new(Guid.NewGuid(), "orders", "orders.placed", 1, Json("{}"), tenant),
                    Token
                );
                await harness
                    .DueIntents()
                    .StageAsync(
                        transaction,
                        Occurrence(tenant),
                        Due,
                        new(Guid.NewGuid(), "route", "name", 1, Json("{}"), tenant),
                        Token
                    );
            });
        }

        string role = "backlog_" + Guid.NewGuid().ToString("N");
        await harness.ExecuteAsync(
            $"""
            CREATE ROLE "{role}" LOGIN PASSWORD 'proof';
            GRANT USAGE ON SCHEMA billing TO "{role}";
            GRANT SELECT (subscription_key, processed_at, dead_lettered_at, available_at, received_at)
                ON {harness.Storage.InboxTable} TO "{role}";
            GRANT SELECT (scope_key, state, due_at) ON {harness.DueIntentTable} TO "{role}";
            ALTER TABLE {harness.Storage.InboxTable} ENABLE ROW LEVEL SECURITY;
            ALTER TABLE {harness.DueIntentTable} ENABLE ROW LEVEL SECURITY;
            CREATE POLICY admitted ON {harness.Storage.InboxTable} TO "{role}" USING (tenant_key = 'alpha');
            CREATE POLICY admitted ON {harness.DueIntentTable} TO "{role}" USING (tenant_key = 'alpha');
            """
        );
        await using var restricted = new NpgsqlConnection(
            new NpgsqlConnectionStringBuilder(Connection(harness))
            {
                Username = role,
                Password = "proof",
            }.ConnectionString
        );
        await restricted.OpenAsync(Token);
        await using var transaction = await restricted.BeginTransactionAsync(Token);

        var inbox = await harness.Storage.InboxBacklogAsync(transaction);
        var intents = await harness.BacklogAsync(transaction);

        Assert.Equal("alpha", Assert.Single(inbox.Subscriptions).SubscriptionKey);
        Assert.Equal("alpha", Assert.Single(intents.Scopes).ScopeKey);
    }

    private static string Connection(DueIntentHarness<BillingStore> harness) =>
        ((PostgresBilling.Harness<BillingStore>)harness.Storage).Connection;
}
