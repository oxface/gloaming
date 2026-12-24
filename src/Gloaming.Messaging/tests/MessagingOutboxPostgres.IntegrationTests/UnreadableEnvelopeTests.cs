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

    [Fact]
    public async Task UnreadableMessage_ClaimSupersededBeforeRecording_IsNotRecordedUntilReclaimed()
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
    public async Task UnreadableMessage_WhenAccountingFails_KeepsItsClaimWhileLaterWorkProceeds()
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
    public async Task UnreadableMessage_OnDispatch_EmitsAFailedAttemptNamingOnlyTheMessage(
        bool accountingFails
    )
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
                    new() { LeaseDuration = TimeSpan.FromSeconds(30), RetryDelay = TimeSpan.Zero },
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
        Assert.Equal(
            [
                "error.type",
                "gloaming.messaging.result",
                "messaging.message.id",
                "messaging.operation.name",
            ],
            failed.TagObjects.Select(tag => tag.Key).Order(StringComparer.Ordinal)
        );
        Assert.Empty(failed.Links);
        // A recorded failure is logged within the attempt; a thrown one is left to the caller.
        if (accountingFails)
        {
            Assert.Empty(logger.Errors);
        }
        else
        {
            var logged = Assert.Single(logger.Errors);
            Assert.Equal(failed.Context, logged.Context);
            Assert.Null(logged.Failure);
        }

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
                new() { LeaseDuration = TimeSpan.FromSeconds(30), RetryDelay = TimeSpan.Zero },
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
