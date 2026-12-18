using System.Data.Common;
using System.Diagnostics;
using System.Text.Json;
using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Messaging.Postgres;
using Gloaming.Messaging.TestSupport;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using static Gloaming.Messaging.OutboxPostgres.IntegrationTests.OutboxProof;
using static Gloaming.Messaging.OutboxPostgres.IntegrationTests.OutboxRecoveryProof;

namespace Gloaming.Messaging.OutboxPostgres.IntegrationTests;

// Since payload admission, only direct SQL can retain a row that current admission rejects.
[Collection("Outbox telemetry")]
public sealed class UnreadableEnvelopeTests(PostgreSqlFixture postgres)
{
    private static readonly Policy Forbidden = new(_ =>
        throw new InvalidOperationException("policy must not run")
    );

    [Theory]
    [InlineData("depth")]
    [InlineData("budget")]
    [InlineData("name")]
    public async Task UnreadableRowIsDeadLetteredWithoutStallingTheQueue(string defect)
    {
        string connection = await DatabaseAsync(postgres);
        var unreadable = await EnqueueAsync(connection);
        var later = await EnqueueAsync(connection);
        await CorruptAsync(connection, unreadable.MessageId, defect);
        var retained = await RetainedAsync(connection, unreadable.MessageId);
        var publisher = new RecordingPublisher();

        await DispatchUnreadableAsync(connection, publisher);
        var stopped = await LifecycleAsync(connection, unreadable.MessageId);
        Assert.Equal(1, stopped.Attempts);
        Assert.Equal(1, stopped.FailureCount);
        Assert.Equal(1, stopped.FailuresSinceRedrive);
        Assert.Equal(2, stopped.Revision);
        Assert.Equal("materialization-failed", stopped.LastFailureCode);
        Assert.NotNull(stopped.LastFailedAt);
        Assert.NotNull(stopped.DeadLetteredAt);
        Assert.Null(stopped.LeaseToken);
        Assert.Null(stopped.LeaseUntil);
        Assert.Null(stopped.DispatchedAt);
        Assert.Equal(retained, await RetainedAsync(connection, unreadable.MessageId));
        Assert.Empty(publisher.Messages);

        await using (var next = Context(connection))
            Assert.Equal(
                OutboxDispatchResult.Published,
                await Dispatcher(next, publisher).DispatchNextAsync(Token)
            );
        await using (var empty = Context(connection))
            Assert.Equal(
                OutboxDispatchResult.NoWork,
                await Dispatcher(empty, publisher).DispatchNextAsync(Token)
            );
        Assert.Equal(later.MessageId, Assert.Single(publisher.Messages).MessageId);
        var listed = Assert.Single(
            (
                await StoreAsync(connection, store =>
                    store.ListAsync(
                        "exports",
                        new(FailureCode: MessagingFailureCodes.MaterializationFailed),
                        Token
                    )
                )
            ).Items
        );
        Assert.Equal(unreadable.MessageId, listed.MessageId);
        Assert.Equal("materialization-failed", listed.LastFailureCode);

        // Operator retry without repair returns the row to the same fixed accounting.
        Assert.Equal(
            OutboxRetryResult.Retried,
            await StoreAsync(connection, store =>
                store.RetryAsync("exports", unreadable.MessageId, stopped.Revision, Token)
            )
        );
        await DispatchUnreadableAsync(connection, publisher);
        var again = await LifecycleAsync(connection, unreadable.MessageId);
        Assert.Equal(2, again.Attempts);
        Assert.Equal(2, again.FailureCount);
        Assert.Equal(1, again.FailuresSinceRedrive);
        Assert.Equal(1, again.RedriveCount);
        Assert.Equal(stopped.Revision + 3, again.Revision);
        Assert.NotNull(again.DeadLetteredAt);
        Assert.Single(publisher.Messages);
    }

    [Fact]
    public async Task ASupersededClaimLeavesRebuildFailureUnrecorded()
    {
        string connection = await DatabaseAsync(postgres);
        var unreadable = await EnqueueAsync(connection);
        await CorruptAsync(connection, unreadable.MessageId, "name");
        // The dispatcher begins its transactions with ADO.NET, so EF transaction interceptors
        // don't see them. Npgsql tags a command only after starting its activity, so the claim is
        // recognized when it stops, and a successor's claim replaces the token when the next
        // command of this dispatch starts, after the claim committed and before accounting locks
        // the row.
        using var probe = new ActivitySource("Gloaming.Tests.SupersededClaim");
        ActivityTraceId trace = default;
        bool claimed = false;
        bool superseded = false;
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name is "Npgsql" || source == probe,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) =>
                ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                if (
                    activity.Source.Name == "Npgsql"
                    && activity.TraceId == trace
                    && activity.GetTagItem("db.query.text") is string text
                    && text.Contains("FOR UPDATE SKIP LOCKED", StringComparison.Ordinal)
                )
                    claimed = true;
            },
            ActivityStarted = activity =>
            {
                if (
                    activity.Source.Name == "Npgsql"
                    && activity.TraceId == trace
                    && claimed
                    && !superseded
                )
                {
                    superseded = true;
                    SupersedeAsync(connection).GetAwaiter().GetResult();
                }
            },
        };
        ActivitySource.AddActivityListener(listener);
        await using (var database = Context(connection))
        using (var dispatch = probe.StartActivity("dispatch")!)
        {
            trace = dispatch.TraceId;
            Assert.Equal(
                OutboxDispatchResult.ClaimLost,
                await Dispatcher(database, new()).DispatchNextAsync(Token)
            );
        }

        Assert.True(superseded);

        // The accounting fence rejected the replaced token. The successor's lease has ended, so
        // the row is claimable.
        var lost = await LifecycleAsync(connection, unreadable.MessageId);
        Assert.Equal(1, lost.Attempts);
        Assert.Equal(0, lost.FailureCount);
        Assert.Equal(1, lost.Revision);
        Assert.Null(lost.DeadLetteredAt);
        Assert.Null(lost.LastFailureCode);
        Assert.NotNull(lost.LeaseToken);

        await DispatchUnreadableAsync(connection, new());
        var stopped = await LifecycleAsync(connection, unreadable.MessageId);
        Assert.Equal(2, stopped.Attempts);
        Assert.Equal(1, stopped.FailureCount);
        Assert.NotNull(stopped.DeadLetteredAt);
        Assert.NotEqual(lost.LeaseToken, stopped.LeaseToken);
    }

    [Fact]
    public async Task UnconfirmedAccountingKeepsTheClaimAndLaterWorkProceeds()
    {
        string connection = await DatabaseAsync(postgres);
        var unreadable = await EnqueueAsync(connection);
        var later = await EnqueueAsync(connection);
        await CorruptAsync(connection, unreadable.MessageId, "depth");
        await SqlAsync(
            connection,
            "ALTER TABLE messages.pending ADD CONSTRAINT reject_accounting CHECK (failure_count = 0)"
        );

        await using (var database = Context(connection))
        {
            var failure = await Assert.ThrowsAsync<OutboxFailureAccountingException>(() =>
                Dispatcher(database, new()).DispatchNextAsync(Token)
            );
            Assert.Equal(unreadable.MessageId, failure.MessageId);
            Assert.IsAssignableFrom<JsonException>(failure.PublicationFailure);
            Assert.Equal(
                PostgresErrorCodes.CheckViolation,
                Assert.IsType<PostgresException>(failure.AccountingFailure).SqlState
            );
        }

        var claimed = await LifecycleAsync(connection, unreadable.MessageId);
        Assert.Equal(1, claimed.Attempts);
        Assert.Equal(0, claimed.FailureCount);
        Assert.Null(claimed.DeadLetteredAt);
        Assert.NotNull(claimed.LeaseToken);

        // The committed lease excludes the unreadable row, so the next row is claimable.
        var publisher = new RecordingPublisher();
        await using (var next = Context(connection))
            Assert.Equal(
                OutboxDispatchResult.Published,
                await Dispatcher(next, publisher).DispatchNextAsync(Token)
            );
        Assert.Equal(later.MessageId, Assert.Single(publisher.Messages).MessageId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnreadableRowEmitsFailedAttemptUsingOnlyRetainedIdentity(bool accountingFails)
    {
        string connection = await DatabaseAsync(postgres);
        var unreadable = await EnqueueAsync(connection);
        await CorruptAsync(connection, unreadable.MessageId, "name");
        if (accountingFails)
            await SqlAsync(
                connection,
                "ALTER TABLE messages.pending ADD CONSTRAINT reject_accounting CHECK (failure_count = 0)"
            );

        using var probe = new MessagingTelemetryProbe();
        var logger = new ContextLogger<object>();
        await using (var database = Context(connection))
        {
            var dispatch = RegisteredDispatcher
                .Create(
                    database,
                    new RecordingPublisher(),
                    new(TimeSpan.FromSeconds(30), TimeSpan.Zero),
                    logger: logger
                )
                .DispatchNextAsync(Token);
            if (accountingFails)
                await Assert.ThrowsAsync<OutboxFailureAccountingException>(() => dispatch);
            else
                Assert.Equal(OutboxDispatchResult.FailureRecorded, await dispatch);
        }

        var failed = Assert.Single(probe.Spans);
        Assert.Equal(ActivityStatusCode.Error, failed.Status);
        Assert.Equal(unreadable.MessageId.ToString(), failed.GetTagItem("messaging.message.id"));
        Assert.Equal("failed", failed.GetTagItem("gloaming.messaging.result"));
        Assert.Null(failed.GetTagItem("gloaming.messaging.correlation_id"));
        Assert.Null(failed.GetTagItem("gloaming.messaging.causation_id"));
        Assert.Empty(failed.Links);
        var logged = Assert.Single(logger.Errors);
        Assert.Equal(failed.Context, logged.Context);
        Assert.Null(logged.Failure);
        var count = Assert.Single(probe.Metrics, m =>
            m.Instrument == "gloaming.messaging.attempts"
        );
        Assert.Equal("dispatch", count.Operation);
        Assert.Equal("failed", count.Result);
    }

    private static async Task DispatchUnreadableAsync(
        string connection,
        RecordingPublisher publisher
    )
    {
        await using var database = Context(connection);
        var dispatch = RegisteredDispatcher
            .Create(
                database,
                publisher,
                new(TimeSpan.FromSeconds(30), TimeSpan.Zero),
                failurePolicy: Forbidden
            )
            .DispatchNextAsync(Token);
        Assert.Equal(OutboxDispatchResult.FailureRecorded, await dispatch);
    }

    private static Task CorruptAsync(string connection, Guid messageId, string defect)
    {
        string change = defect switch
        {
            "depth" => $"payload = '{new string('[', 70) + new string(']', 70)}'::jsonb",
            "budget" =>
                $"payload = '[{string.Join(",", Enumerable.Repeat("1e131000", 9))}]'::jsonb",
            _ => "message_name = ''",
        };
        // Keep the corrupted row first in dispatch order.
        return SqlAsync(
            connection,
            $"""
            UPDATE messages.pending
            SET {change}, available_at = clock_timestamp() - interval '1 minute'
            WHERE message_id = '{messageId}'
            """
        );
    }

    // Digest of the retained envelope columns, so stopping a row proves it left them unchanged.
    private static async Task<string> RetainedAsync(string connection, Guid messageId)
    {
        await using var database = new NpgsqlConnection(connection);
        await database.OpenAsync(Token);
        await using var command = new NpgsqlCommand(
            $"""
            SELECT md5(concat_ws('|', destination, message_name, schema_version, payload::text,
                                 tenant_key, correlation_id, causation_id, trace_parent, trace_state))
            FROM messages.pending WHERE message_id = '{messageId}'
            """,
            database
        );
        return (string)(await command.ExecuteScalarAsync(Token))!;
    }

    // Projects lifecycle metadata only; the provider cannot read every corrupted payload.
    private static async Task<Lifecycle> LifecycleAsync(string connection, Guid messageId)
    {
        await using var database = Context(connection);
        return await database
            .Set<OutboxRow>()
            .AsNoTracking()
            .Where(row => row.MessageId == messageId)
            .Select(row => new Lifecycle(
                row.Attempts,
                row.Revision,
                row.FailureCount,
                row.FailuresSinceRedrive,
                row.RedriveCount,
                row.LastFailureCode,
                row.LastFailedAt,
                row.DeadLetteredAt,
                row.DispatchedAt,
                row.LeaseToken,
                row.LeaseUntil
            ))
            .SingleAsync(Token);
    }

    private sealed record Lifecycle(
        long Attempts,
        long Revision,
        long FailureCount,
        long FailuresSinceRedrive,
        long RedriveCount,
        string? LastFailureCode,
        DateTimeOffset? LastFailedAt,
        DateTimeOffset? DeadLetteredAt,
        DateTimeOffset? DispatchedAt,
        Guid? LeaseToken,
        DateTimeOffset? LeaseUntil
    );
}
