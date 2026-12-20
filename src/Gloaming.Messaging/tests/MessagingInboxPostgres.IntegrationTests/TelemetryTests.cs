using System.Diagnostics;
using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Messaging.TestSupport;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Gloaming.Messaging.InboxPostgres.IntegrationTests;

[CollectionDefinition("Inbox telemetry", DisableParallelization = true)]
public sealed class InboxTelemetryProofs;

[Collection("Inbox telemetry")]
public sealed class TelemetryTests(PostgreSqlFixture postgres)
{
    private const string Parent = "00-12345678901234567890123456789012-1234567890123456-01";

    private static IncomingMessage Message(
        Guid? id = null,
        string? parent = Parent,
        string json = "{\"value\":1}"
    )
    {
        var original = InboxProof.Message(id, json);
        return new(
            original.MessageId,
            original.ProducerKey,
            original.MessageName,
            original.SchemaVersion,
            original.Payload,
            original.TenantKey,
            original.CorrelationId,
            original.CausationId,
            parent,
            "proof=first"
        );
    }

    [Fact]
    public async Task CompetingIntakeIgnoresChangedDiagnosticsAndRetainsCommittedWinner()
    {
        string connection = await InboxProof.DatabaseAsync(postgres);
        await using var provider = InboxProof.Provider(connection);
        var first = Message();
        await using var scope = provider.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<InboxConsumer>();
        await using var transaction = await database.Database.BeginTransactionAsync(
            InboxProof.Token
        );
        Assert.Equal(
            InboxReceiveResult.Queued,
            await scope
                .ServiceProvider.GetRequiredService<IInbox<InboxConsumer>>()
                .ReceiveAsync(transaction.GetDbTransaction(), "render", first, InboxProof.Token)
        );

        var duplicate = InboxProof.ReceiveAsync(
            provider,
            Message(first.MessageId, "changed-attempt")
        );
        await InboxProof.WaitAsync(async () =>
        {
            // Poll outside the intake transaction so PostgreSQL does not retain an old statistics snapshot.
            await using var observer = InboxProof.Context(connection);
            return await observer
                    .Database.SqlQueryRaw<long>(
                        "SELECT count(*) AS \"Value\" FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'"
                    )
                    .SingleAsync(InboxProof.Token) > 0;
        });
        await transaction.CommitAsync(InboxProof.Token);
        Assert.Equal(InboxReceiveResult.AlreadyReceived, await duplicate);

        await using var fresh = InboxProof.Context(connection);
        var retained = await fresh.Set<InboxRow>().SingleAsync(InboxProof.Token);
        Assert.Equal(Parent, retained.TraceParent);
        Assert.Equal("proof=first", retained.TraceState);
        await Assert.ThrowsAsync<InboxMessageConflictException>(() =>
            InboxProof.ReceiveAsync(
                provider,
                Message(first.MessageId, "changed-attempt", "{\"value\":2}")
            )
        );
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedOrCancelledHandlingRollsBackAndFreshProcessingLinksRetainedContext(
        bool cancel
    )
    {
        string connection = await InboxProof.DatabaseAsync(postgres);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(InboxProof.Token);
        var scenario = new HandlerScenario
        {
            OnHandle = async (db, message, token) =>
            {
                db.Add(new HandledItem { Id = message.MessageId, Value = 9 });
                await db.SaveChangesAsync(token);
                if (cancel)
                {
                    cancellation.Cancel();
                    token.ThrowIfCancellationRequested();
                }
                throw new InvalidOperationException("handler failed after save");
            },
        };
        var logger = new ContextLogger<object>();
        var services = InboxProof.Services(connection, scenario);
        services.AddSingleton<ILoggerFactory>(new ProbeLoggerFactory(logger));
        // Replace the fixture's NullLogger registration so callable processing uses this logger.
        services.AddSingleton(typeof(ILogger<>), typeof(Logger<>));
        await using var provider = services.BuildServiceProvider();
        var incoming = Message();
        await InboxProof.ReceiveAsync(provider, incoming);
        using var probe = new MessagingTelemetryProbe();
        if (cancel)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                InboxProof.ProcessAsync(provider, cancellation.Token)
            );
        else
            Assert.Equal(
                InboxProcessingResult.FailureRecorded,
                await InboxProof.ProcessAsync(provider)
            );

        await using (var read = InboxProof.Context(connection))
        {
            Assert.Empty(await read.Set<HandledItem>().ToArrayAsync(InboxProof.Token));
            var pending = await read.Set<InboxRow>().SingleAsync(InboxProof.Token);
            Assert.Null(pending.ProcessedAt);
            // A cancelled step records no failure; a failed one records exactly one.
            Assert.Equal(cancel ? 0 : 1, pending.FailureCount);
        }

        var failed = Assert.Single(probe.Spans);
        Assert.Equal(
            cancel ? "cancelled" : "failed",
            failed.GetTagItem("gloaming.messaging.result")
        );
        if (!cancel)
        {
            Assert.Equal(ActivityStatusCode.Error, failed.Status);
            Assert.Equal(failed.Context, Assert.Single(logger.Errors).Context);
        }

        scenario.OnHandle = null;
        await InboxProof.ReadyAsync(connection);
        Assert.Equal(InboxProcessingResult.Processed, await InboxProof.ProcessAsync(provider));
        var success = probe.Spans.Last();
        Assert.Equal(ActivityKind.Consumer, success.Kind);
        Assert.Equal(ActivityStatusCode.Ok, success.Status);
        Assert.NotEqual(failed.TraceId, success.TraceId);
        foreach (var span in probe.Spans)
            Assert.Equal(
                ActivitySpanId.CreateFromString(Parent.AsSpan(36, 16)),
                Assert.Single(span.Links).Context.SpanId
            );

        await using var recovered = InboxProof.Context(connection);
        Assert.Single(await recovered.Set<HandledItem>().ToArrayAsync(InboxProof.Token));
        Assert.NotNull((await recovered.Set<InboxRow>().SingleAsync(InboxProof.Token)).ProcessedAt);
        Assert.Equal(2, probe.Metrics.Count(m => m.Instrument == "gloaming.messaging.attempts"));
        Assert.All(probe.Metrics, measurement => Assert.Equal("process", measurement.Operation));
        Assert.Equal(InboxProcessingResult.NoWork, await InboxProof.ProcessAsync(provider));
        Assert.Equal(2, probe.Spans.Count);
        Assert.Equal(4, probe.Metrics.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnreadableEnvelopeEmitsFailedAttemptUsingOnlyRetainedIdentity(
        bool accountingFails
    )
    {
        string connection = await InboxProof.DatabaseAsync(postgres);
        var logger = new ContextLogger<object>();
        var services = InboxProof.Services(connection);
        services.AddSingleton<ILoggerFactory>(new ProbeLoggerFactory(logger));
        services.AddSingleton(typeof(ILogger<>), typeof(Logger<>));
        await using var provider = services.BuildServiceProvider();
        var unreadable = Message(json: "{\"value\":\"do-not-log-retained-payload\"}");
        var later = Message();
        await InboxProof.ReceiveAsync(provider, unreadable);
        await InboxProof.ReceiveAsync(provider, later);
        await InboxProof.SqlAsync(
            connection,
            $"UPDATE receiver.inbox SET correlation_id = '', available_at = clock_timestamp() - interval '1 minute' WHERE message_id = '{unreadable.MessageId}'"
        );
        if (accountingFails)
            await InboxProof.SqlAsync(
                connection,
                "ALTER TABLE receiver.inbox ADD CONSTRAINT reject_accounting CHECK (failure_count = 0)"
            );

        using var probe = new MessagingTelemetryProbe();
        if (accountingFails)
        {
            var error = await Assert.ThrowsAsync<InboxFailureAccountingException>(() =>
                InboxProof.ProcessAsync(provider)
            );
            Assert.IsType<Npgsql.PostgresException>(error.AccountingFailure);
        }
        else
        {
            Assert.Equal(
                InboxProcessingResult.FailureRecorded,
                await InboxProof.ProcessAsync(provider)
            );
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
        Assert.Equal("process", count.Operation);
        Assert.Equal("failed", count.Result);

        if (!accountingFails)
            Assert.Equal(InboxProcessingResult.Processed, await InboxProof.ProcessAsync(provider));

        await using var read = InboxProof.Context(connection);
        var rows = read.Set<InboxRow>();
        Assert.Equal(
            accountingFails ? 0 : 1,
            (
                await rows.SingleAsync(
                    row => row.MessageId == unreadable.MessageId,
                    InboxProof.Token
                )
            ).FailureCount
        );
        var laterRow = await rows.SingleAsync(
            row => row.MessageId == later.MessageId,
            InboxProof.Token
        );
        Assert.Equal(accountingFails, laterRow.ProcessedAt is null);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("00-12345678901234567890123456789012-1234567890123456-00")]
    public async Task DiagnosticsNeverDecideBusinessProcessing(string? parent)
    {
        string connection = await InboxProof.DatabaseAsync(postgres);
        await using var provider = InboxProof.Provider(connection);
        await InboxProof.ReceiveAsync(provider, Message(parent: parent));
        using var probe = new MessagingTelemetryProbe();
        Assert.Equal(InboxProcessingResult.Processed, await InboxProof.ProcessAsync(provider));
        var span = Assert.Single(probe.Spans);
        if (parent is null)
            Assert.Empty(span.Links);
        else
            Assert.Equal(ActivityTraceFlags.None, Assert.Single(span.Links).Context.TraceFlags);
        Assert.Contains(probe.Metrics, metric => metric.Result == "processed");
    }

    private sealed class ProbeLoggerFactory(ContextLogger<object> logger) : ILoggerFactory
    {
        public ILogger CreateLogger(string categoryName) => logger;

        public void AddProvider(ILoggerProvider provider) { }

        public void Dispose() { }
    }
}
