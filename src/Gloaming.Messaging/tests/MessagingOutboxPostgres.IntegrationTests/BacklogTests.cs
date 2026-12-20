using System.Text.Json;
using System.Transactions;
using Gloaming.Messaging.Postgres;
using Gloaming.Messaging.TestSupport;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using static Gloaming.Messaging.OutboxPostgres.IntegrationTests.OutboxProof;
using static Gloaming.Messaging.OutboxPostgres.IntegrationTests.OutboxRecoveryProof;
using IsolationLevel = System.Data.IsolationLevel;

namespace Gloaming.Messaging.OutboxPostgres.IntegrationTests;

public sealed class BacklogTests(PostgreSqlFixture postgres)
{
    [Fact]
    public async Task EmptyRouteIsAnObservedEmptySnapshotWithoutRequiringDispatcherRegistration()
    {
        string connection = await DatabaseAsync(postgres);
        await using var database = Context(connection);
        var snapshot = await database.ReadBacklogAsync("exports", Token);
        Assert.Equal(0, snapshot.Pending);
        Assert.Equal(0, snapshot.Eligible);
        Assert.Equal(0, snapshot.Delayed);
        Assert.Equal(0, snapshot.Leased);
        Assert.Equal(0, snapshot.DeadLetters);
        Assert.Null(snapshot.OldestEligibleAge);
        Assert.NotEqual(default, snapshot.ObservedAt);
    }

    // A missing table or an unreachable server is unknown, not an empty backlog.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingStorageThrowsInsteadOfReportingAnEmptyBacklog(bool unreachable)
    {
        string connection = unreachable
            ? "Host=127.0.0.1;Port=1;Database=unused;Username=unused;Timeout=1"
            : await postgres.CreateDatabaseAsync(Token);
        await using var database = Context(connection);
        var error = await Assert.ThrowsAnyAsync<Exception>(() =>
            database.ReadBacklogAsync("exports", Token)
        );
        if (unreachable)
            // Npgsql 11's default execution strategy no longer wraps transient failures.
            Assert.IsType<NpgsqlException>(error);
        else
            Assert.Equal(
                PostgresErrorCodes.UndefinedTable,
                Assert.IsType<PostgresException>(error).SqlState
            );
    }

    [Fact]
    public async Task SnapshotCarriesOnlyAggregateCountsAndAge()
    {
        string connection = await DatabaseAsync(postgres);
        await EnqueueAsync(
            connection,
            new(Guid.NewGuid(), "exports", "render", 1, Message().Payload, "tenant-alpha")
        );
        await using var database = Context(connection);
        var snapshot = await database.ReadBacklogAsync("exports", Token);
        using var json = JsonSerializer.SerializeToDocument(snapshot);
        Assert.Equal(
            [
                "DeadLetters",
                "Delayed",
                "Eligible",
                "Leased",
                "ObservedAt",
                "OldestEligibleAge",
                "Pending",
            ],
            json.RootElement.EnumerateObject().Select(property => property.Name).Order()
        );
    }

    [Fact]
    public async Task MixedStatePartitionsOneRouteAndAgesTheOldestEligibleOriginalInsertion()
    {
        string connection = await DatabaseAsync(postgres);
        var messages = new List<OutgoingMessage>();
        for (int i = 0; i < 7; i++)
            messages.Add(await EnqueueAsync(connection));

        await EnqueueAsync(
            connection,
            new(Guid.NewGuid(), "other", "render", 1, Message().Payload)
        );
        await SqlAsync(
            connection,
            $"""
            UPDATE messages.pending SET queued_at = clock_timestamp() - interval '10 minutes'
                WHERE message_id = '{messages[0].MessageId}';
            UPDATE messages.pending SET lease_token = gen_random_uuid(), lease_until = clock_timestamp() - interval '1 minute',
                attempts = 1, revision = 1 WHERE message_id = '{messages[1].MessageId}';
            UPDATE messages.pending SET available_at = clock_timestamp() + interval '1 hour'
                WHERE message_id IN ('{messages[2].MessageId}', '{messages[4].MessageId}');
            UPDATE messages.pending SET lease_token = gen_random_uuid(), lease_until = clock_timestamp() + interval '1 hour',
                attempts = 1, revision = 1 WHERE message_id IN ('{messages[
                3
            ].MessageId}', '{messages[4].MessageId}');
            UPDATE messages.pending SET attempts = 1, revision = 2, failure_count = 1, failures_since_redrive = 1,
                last_failed_at = clock_timestamp(), last_failure_code = 'review', dead_lettered_at = clock_timestamp()
                WHERE message_id = '{messages[5].MessageId}';
            UPDATE messages.pending SET attempts = 1, revision = 2, dispatched_at = clock_timestamp()
                WHERE message_id = '{messages[6].MessageId}';
            """
        );
        await using var database = Context(connection);
        var snapshot = await database.ReadBacklogAsync("exports", Token);
        Assert.Equal(5, snapshot.Pending);
        Assert.Equal(2, snapshot.Eligible);
        Assert.Equal(1, snapshot.Delayed);
        Assert.Equal(2, snapshot.Leased);
        Assert.Equal(1, snapshot.DeadLetters);
        Assert.Equal(
            snapshot.ObservedAt - (await ReadAsync(connection, messages[0].MessageId)).QueuedAt,
            snapshot.OldestEligibleAge
        );
        await ExpireAsync(connection);
        var expired = await database.ReadBacklogAsync("exports", Token);
        Assert.Equal(5, expired.Pending);
        Assert.Equal(3, expired.Eligible);
        Assert.Equal(2, expired.Delayed);
        Assert.Equal(0, expired.Leased);
        Assert.Equal(1, expired.DeadLetters);
        Assert.Equal(1, (await ReadAsync(connection, messages[1].MessageId)).Attempts);
        Assert.Equal(1, (await ReadAsync(connection, messages[1].MessageId)).Revision);
    }

    [Fact]
    public async Task UncommittedInsertsAndLockedChangesDoNotBlockOrBecomeVisibleBeforeCommit()
    {
        string connection = await DatabaseAsync(postgres);
        await EnqueueAsync(connection);
        await using var writer = Context(connection);
        await using var transaction = await writer.Database.BeginTransactionAsync(
            IsolationLevel.ReadCommitted,
            Token
        );
        await writer.Database.ExecuteSqlRawAsync(
            "UPDATE messages.pending SET available_at = clock_timestamp() + interval '1 hour'",
            Token
        );
        await new PostgresOutbox<OutboxConsumer>(Table).EnqueueAsync(
            transaction.GetDbTransaction(),
            Message(),
            Token
        );

        var inside = await PostgresOutboxDiagnostics.ReadBacklogAsync(
            transaction.GetDbTransaction(),
            Table,
            "exports",
            Token
        );
        Assert.Equal(2, inside.Pending);
        Assert.Equal(1, inside.Eligible);
        Assert.Equal(1, inside.Delayed);

        await using var reader = Context(connection);
        await using var readerTransaction = await reader.Database.BeginTransactionAsync(
            IsolationLevel.ReadCommitted,
            Token
        );
        var before = await PostgresOutboxDiagnostics
            .ReadBacklogAsync(readerTransaction.GetDbTransaction(), Table, "exports", Token)
            .WaitAsync(TimeSpan.FromSeconds(5), Token);
        Assert.Equal(1, before.Pending);
        Assert.Equal(1, before.Eligible);
        Assert.Equal(0, before.Delayed);
        await transaction.CommitAsync(Token);
        var after = await PostgresOutboxDiagnostics.ReadBacklogAsync(
            readerTransaction.GetDbTransaction(),
            Table,
            "exports",
            Token
        );
        Assert.Equal(2, after.Pending);
        Assert.Equal(1, after.Eligible);
        Assert.Equal(1, after.Delayed);
    }

    [Fact]
    public async Task MetadataOnlySelectRoleSeesOnlyRlsAdmittedRowsAndCannotReadPayloadOrWrite()
    {
        string connection = await DatabaseAsync(postgres);
        await EnqueueAsync(connection);
        await EnqueueAsync(
            connection,
            new(Guid.NewGuid(), "exports", "render", 1, Message().Payload, "tenant-beta")
        );
        string role = "backlog_" + Guid.NewGuid().ToString("N");
        await SqlAsync(
            connection,
            $"""
            CREATE ROLE "{role}" LOGIN PASSWORD 'diagnostic-proof';
            GRANT USAGE ON SCHEMA messages TO "{role}";
            GRANT SELECT (route_key, dispatched_at, dead_lettered_at, available_at, lease_until, queued_at)
                ON messages.pending TO "{role}";
            ALTER TABLE messages.pending ENABLE ROW LEVEL SECURITY;
            CREATE POLICY admitted_backlog ON messages.pending TO "{role}" USING (tenant_key = 'tenant-alpha');
            """
        );
        string restricted = new NpgsqlConnectionStringBuilder(connection)
        {
            Username = role,
            Password = "diagnostic-proof",
        }.ConnectionString;
        await using var database = Context(restricted);
        Assert.Equal(1, (await database.ReadBacklogAsync("exports", Token)).Pending);
        await using var denied = new NpgsqlConnection(restricted);
        await denied.OpenAsync(Token);
        foreach (
            string sql in new[]
            {
                "SELECT payload FROM messages.pending",
                "UPDATE messages.pending SET attempts = 1",
            }
        )
        {
            await using var command = new NpgsqlCommand(sql, denied);
            var error = await Assert.ThrowsAsync<PostgresException>(() =>
                command.ExecuteNonQueryAsync(Token)
            );
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, error.SqlState);
        }
    }

    // Diagnostics read on the caller's transaction, which must be ReadCommitted so the counts and
    // age come from one statement snapshot, and must not sit beside an ambient transaction.
    [Theory]
    [InlineData("repeatable-read")]
    [InlineData("serializable")]
    [InlineData("ambient")]
    public async Task ObservationRequiresTheCallersReadCommittedTransactionWithoutAnAmbientOne(
        string callerState
    )
    {
        string connection = await DatabaseAsync(postgres);
        await EnqueueAsync(connection);
        await using var database = Context(connection);
        await using var transaction = await database.Database.BeginTransactionAsync(
            callerState switch
            {
                "repeatable-read" => IsolationLevel.RepeatableRead,
                "serializable" => IsolationLevel.Serializable,
                _ => IsolationLevel.ReadCommitted,
            },
            Token
        );
        using var ambient =
            callerState == "ambient"
                ? new TransactionScope(TransactionScopeAsyncFlowOption.Enabled)
                : null;
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            PostgresOutboxDiagnostics.ReadBacklogAsync(
                transaction.GetDbTransaction(),
                Table,
                "exports",
                Token
            )
        );
    }

    // Retention keeps dispatched rows, so a read that scanned them would cost the retained
    // history on every poll. Both counts use a partial index, and no dispatched row is read.
    [Fact]
    public async Task BacklogReadUsesThePendingAndDeadLetterIndexesAndNoDispatchedRow()
    {
        string connection = await DatabaseAsync(postgres);
        await SqlAsync(
            connection,
            """
            INSERT INTO messages.pending (message_id, route_key, message_name, schema_version, payload, attempts, dispatched_at)
            SELECT gen_random_uuid(), 'exports', 'exports.render', 2, '{}'::jsonb, 1, clock_timestamp()
            FROM generate_series(1, 10000);
            INSERT INTO messages.pending (message_id, route_key, message_name, schema_version, payload, attempts)
            SELECT gen_random_uuid(), CASE WHEN g % 2 = 0 THEN 'exports' ELSE 'other' END, 'exports.render', 2, '{}'::jsonb, 0
            FROM generate_series(1, 20) AS g;
            INSERT INTO messages.pending (message_id, route_key, message_name, schema_version, payload, attempts,
                failure_count, failures_since_redrive, last_failed_at, last_failure_code, dead_lettered_at)
            SELECT gen_random_uuid(), 'exports', 'exports.render', 2, '{}'::jsonb, 1, 1, 1, clock_timestamp(), 'failed', clock_timestamp()
            FROM generate_series(1, 3);
            ANALYZE messages.pending;
            """
        );
        using var statements = new PostgresStatements(connection);
        await using (var database = Context(connection))
        {
            var snapshot = await database.ReadBacklogAsync("exports", Token);
            Assert.Equal(10, snapshot.Pending);
            Assert.Equal(3, snapshot.DeadLetters);
        }

        var plan = await PostgresStatements.PlanAsync(
            connection,
            statements.Sent("statement_timestamp()"),
            new Dictionary<string, object> { ["route"] = "exports" },
            Token
        );
        Assert.DoesNotContain(plan, node => node.Type == "Seq Scan");
        Assert.Contains(plan, node =>
            node.IndexDefinition?.EndsWith(
                "WHERE ((dispatched_at IS NULL) AND (dead_lettered_at IS NULL))",
                StringComparison.Ordinal
            ) == true
        );
        Assert.Contains(plan, node =>
            node.IndexDefinition?.EndsWith(
                "WHERE ((dispatched_at IS NULL) AND (dead_lettered_at IS NOT NULL))",
                StringComparison.Ordinal
            ) == true
        );
        Assert.DoesNotContain(plan, node =>
            node.IndexDefinition?.EndsWith(
                "WHERE (dispatched_at IS NOT NULL)",
                StringComparison.Ordinal
            ) == true
        );
    }
}
