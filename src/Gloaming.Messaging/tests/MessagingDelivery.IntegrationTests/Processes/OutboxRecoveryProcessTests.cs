using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Gloaming.Messaging;
using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Messaging.EntityFrameworkCore.Postgres;
using Gloaming.Samples.Messaging.Exports;
using Gloaming.Tests.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Gloaming.Messaging.Delivery.IntegrationTests.Processes;

public sealed class OutboxRecoveryProcessTests(PostgreSqlFixture postgres)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private const string OperatorToken = "process-outbox-operator-proof-0123456789";

    [Fact(Timeout = 90_000)]
    public async Task KillDuringAccountingPreservesBudgetAndRestartedDeadLetterNeedsOperatorRetry()
    {
        var token = TestContext.Current.CancellationToken;
        string connection = await DatabaseAsync();
        var message = await EnqueueAsync(connection);
        await using var rejecting = await Receiver.StartAsync(503);
        await using var barrier = new NpgsqlConnection(connection);
        await barrier.OpenAsync(token);
        await using (
            var command = new NpgsqlCommand(
                """
                SELECT pg_advisory_lock(280022);
                CREATE FUNCTION exports.hold_second_failure() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    IF NEW.failure_count > OLD.failure_count AND OLD.failure_count > 0 THEN
                        PERFORM pg_advisory_xact_lock(280022);
                    END IF;
                    RETURN NEW;
                END; $$;
                CREATE TRIGGER hold_second_failure BEFORE UPDATE ON exports.outgoing_work FOR EACH ROW
                    EXECUTE FUNCTION exports.hold_second_failure();
                """,
                barrier
            )
        )
            await command.ExecuteNonQueryAsync(Token);

        int loggedRejections;
        OutboxMessageRecord inFlight;
        await using (var first = Worker(connection, rejecting.Endpoint, "budget-before-death"))
        {
            await WaitAsync(async () =>
                await ScalarAsync(
                    connection,
                    "SELECT EXISTS (SELECT 1 FROM pg_stat_activity WHERE datname = current_database() AND application_name = 'budget-before-death' AND wait_event = 'advisory')"
                )
            );
            // The held write is the second failure record. A claim that lost its lease before
            // its record adds an attempt and no failure.
            inFlight = await ReadAsync(connection, message.MessageId);
            Assert.Equal(1, inFlight.FailureCount);
            AssertAtLeast(2, inFlight.Attempts);
            AssertCommittedTransitions(inFlight);
            await first.KillAsync(Token);
            loggedRejections = LoggedRejections(first, message.MessageId);
        }

        await using (
            var release = new NpgsqlCommand(
                "SELECT pg_advisory_unlock(280022); DROP TRIGGER hold_second_failure ON exports.outgoing_work",
                barrier
            )
        )
            await release.ExecuteNonQueryAsync(Token);
        // Death rolled the held record back and left the claim for expiry.
        var killed = await ReadAsync(connection, message.MessageId);
        Assert.Equal(inFlight.Revision, killed.Revision);
        Assert.Equal(inFlight.Attempts, killed.Attempts);
        Assert.Equal(1, killed.FailureCount);
        Assert.Equal(1, killed.FailuresSinceRedrive);
        Assert.NotNull(killed.LeaseToken);
        await using (var successor = Worker(connection, rejecting.Endpoint, "budget-after-death"))
        {
            await WaitAsync(async () =>
                (await ReadAsync(connection, message.MessageId)).DeadLetteredAt is not null
            );
            await successor.StopAsync(Token);
            loggedRejections += LoggedRejections(successor, message.MessageId);
        }

        // The budget counts recorded observations: the third dead-letters the message.
        var stopped = await ReadAsync(connection, message.MessageId);
        Assert.Equal(3, stopped.FailureCount);
        Assert.Equal(3, stopped.FailuresSinceRedrive);
        Assert.Equal("export-retry-limit", stopped.LastFailureCode);
        Assert.Null(stopped.LeaseToken);
        AssertAtLeast(killed.Attempts + 2, stopped.Attempts);
        AssertCommittedTransitions(stopped);
        AssertReceived(rejecting, message, loggedRejections, stopped.Attempts);
        // The restarted worker publishes to another receiver, so a request cancelled before the
        // dead letter that the first receiver records late can't count as a later delivery.
        await using var accepting = await Receiver.StartAsync(202);
        await using var restarted = Worker(
            connection,
            accepting.Endpoint,
            "dead-letter-restarted",
            operatorToken: OperatorToken
        );
        string address = await restarted.WaitForOutputAsync("Now listening on:", Token);
        using var client = new HttpClient
        {
            BaseAddress = new Uri(
                address[(address.IndexOf("http", StringComparison.Ordinal))..].Trim()
            ),
        };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            OperatorToken
        );
        var unrelated = await EnqueueAsync(connection);
        await WaitAsync(async () =>
            (await ReadAsync(connection, unrelated.MessageId)).DispatchedAt is not null
        );
        var stillStopped = await ReadAsync(connection, message.MessageId);
        Assert.Equal(stopped.Revision, stillStopped.Revision);
        Assert.Equal(stopped.Attempts, stillStopped.Attempts);
        Assert.DoesNotContain(accepting.Messages, row => row.MessageId == message.MessageId);
        Assert.Equal(
            HttpStatusCode.NoContent,
            (
                await client.PostAsJsonAsync(
                    "/operations/outbox/dead-letters/" + message.MessageId + "/retry",
                    new { expectedRevision = stopped.Revision },
                    Token
                )
            ).StatusCode
        );
        await WaitAsync(async () =>
            (await ReadAsync(connection, message.MessageId)).DispatchedAt is not null
        );
        await restarted.StopAsync(Token);
        // The retry restarts the cycle budget, not the lifetime count.
        var completed = await ReadAsync(connection, message.MessageId);
        Assert.Equal(1, completed.RedriveCount);
        Assert.InRange(completed.FailuresSinceRedrive, 0, 2);
        Assert.Equal(3 + completed.FailuresSinceRedrive, completed.FailureCount);
        Assert.Null(completed.LeaseToken);
        AssertAtLeast(stopped.Attempts + completed.FailuresSinceRedrive + 1, completed.Attempts);
        AssertCommittedTransitions(completed);
        Assert.True(JsonElement.DeepEquals(message.Payload, completed.Payload));
        AssertReceived(rejecting, message, loggedRejections, stopped.Attempts);
        AssertReceived(accepting, message, 1, completed.Attempts - stopped.Attempts);
    }

    [Fact(Timeout = 90_000)]
    public async Task AccountingSqlFaultStopsTheRealHostAndRepairAllowsSameMessageAfterRestart()
    {
        var token = TestContext.Current.CancellationToken;
        string connection = await DatabaseAsync();
        var original = await EnqueueAsync(connection);
        await SqlAsync(
            connection,
            "ALTER TABLE exports.outgoing_work ADD CONSTRAINT accounting_unavailable CHECK (failure_count = 0)"
        );
        await using var rejecting = await Receiver.StartAsync(503);
        int loggedRejections;
        await using (var broken = Worker(connection, rejecting.Endpoint, "accounting-broken"))
        {
            await broken.WaitForExitAsync(token);
            Assert.Contains(
                "Outbox failure accounting was not confirmed",
                broken.Output,
                StringComparison.Ordinal
            );
            Assert.Contains("stopping the worker", broken.Output, StringComparison.Ordinal);
            Assert.Contains("StopHost", broken.Output, StringComparison.Ordinal);
            loggedRejections = LoggedRejections(broken, original.MessageId);
        }

        // The constraint refuses every failure record. A claim that lost its lease before its
        // record adds an attempt and reaches no failure SQL.
        var unrecorded = await ReadAsync(connection, original.MessageId);
        AssertAtLeast(1, unrecorded.Attempts);
        Assert.Equal(0, unrecorded.FailureCount);
        Assert.Null(unrecorded.LastFailureCode);
        Assert.Null(unrecorded.DispatchedAt);
        Assert.NotNull(unrecorded.LeaseToken);
        AssertCommittedTransitions(unrecorded);
        AssertReceived(rejecting, original, loggedRejections, unrecorded.Attempts);
        await SqlAsync(
            connection,
            "ALTER TABLE exports.outgoing_work DROP CONSTRAINT accounting_unavailable"
        );
        await using var accepting = await Receiver.StartAsync(202);
        await using var repaired = Worker(connection, accepting.Endpoint, "accounting-repaired");
        await WaitAsync(async () =>
            (await ReadAsync(connection, original.MessageId)).DispatchedAt is not null
        );
        await repaired.StopAsync(Token);
        var completed = await ReadAsync(connection, original.MessageId);
        Assert.InRange(completed.FailureCount, 0, 2);
        Assert.Equal(completed.FailureCount, completed.FailuresSinceRedrive);
        Assert.Equal(0, completed.RedriveCount);
        Assert.Null(completed.LeaseToken);
        AssertAtLeast(unrecorded.Attempts + completed.FailureCount + 1, completed.Attempts);
        AssertCommittedTransitions(completed);
        Assert.True(JsonElement.DeepEquals(original.Payload, completed.Payload));
        AssertReceived(rejecting, original, loggedRejections, unrecorded.Attempts);
        AssertReceived(accepting, original, 1, completed.Attempts - unrecorded.Attempts);
        Assert.All(rejecting.Messages.Concat(accepting.Messages), received =>
            Assert.Equal(original.MessageId, received.MessageId)
        );
    }

    [Fact(Timeout = 90_000)]
    public async Task AcceptedHttpPublicationThenCompletionFaultStopsHostAndRepairAllowsSameMessageAfterRestart()
    {
        var token = TestContext.Current.CancellationToken;
        string connection = await DatabaseAsync();
        var original = await EnqueueAsync(connection);
        await SqlAsync(
            connection,
            "ALTER TABLE exports.outgoing_work ADD CONSTRAINT completion_unavailable CHECK (dispatched_at IS NULL)"
        );
        await using var refused = await Receiver.StartAsync(202);
        await using (var broken = Worker(connection, refused.Endpoint, "completion-broken"))
        {
            await broken.WaitForExitAsync(token);
            Assert.Contains(
                "Outbox completion was not confirmed for " + original.MessageId,
                broken.Output,
                StringComparison.Ordinal
            );
            Assert.Contains("stopping the worker", broken.Output, StringComparison.Ordinal);
            Assert.Contains("StopHost", broken.Output, StringComparison.Ordinal);
        }

        // The constraint refuses completion after an accepted publication. A claim that timed
        // out or lost its lease before completion adds an attempt; a timeout recorded under a
        // current lease also adds a failure.
        var unconfirmed = await ReadAsync(connection, original.MessageId);
        AssertAtLeast(1, unconfirmed.Attempts);
        Assert.Equal(unconfirmed.FailureCount, unconfirmed.FailuresSinceRedrive);
        Assert.Equal(
            unconfirmed.FailureCount == 0 ? null : "export-transport-transient",
            unconfirmed.LastFailureCode
        );
        Assert.Null(unconfirmed.DispatchedAt);
        Assert.Null(unconfirmed.DeadLetteredAt);
        Assert.NotNull(unconfirmed.LeaseToken);
        // The claim whose completion was refused recorded neither a failure nor a completion.
        AssertAtLeast(unconfirmed.FailureCount + 1, unconfirmed.Attempts);
        AssertCommittedTransitions(unconfirmed);
        // The receiver records a request before it answers 202, so the refused completion
        // followed at least one recorded request.
        AssertReceived(refused, original, 1, unconfirmed.Attempts);
        await SqlAsync(
            connection,
            "ALTER TABLE exports.outgoing_work DROP CONSTRAINT completion_unavailable"
        );
        await using var accepting = await Receiver.StartAsync(202);
        await using var repaired = Worker(connection, accepting.Endpoint, "completion-repaired");
        await WaitAsync(async () =>
            (await ReadAsync(connection, original.MessageId)).DispatchedAt is not null
        );
        await repaired.StopAsync(token);
        var completed = await ReadAsync(connection, original.MessageId);
        Assert.InRange(completed.FailureCount, 0, 2);
        Assert.Equal(completed.FailureCount, completed.FailuresSinceRedrive);
        Assert.Equal(0, completed.RedriveCount);
        Assert.Null(completed.LeaseToken);
        AssertAtLeast(
            unconfirmed.Attempts + completed.FailureCount - unconfirmed.FailureCount + 1,
            completed.Attempts
        );
        AssertCommittedTransitions(completed);
        Assert.True(JsonElement.DeepEquals(original.Payload, completed.Payload));
        AssertReceived(refused, original, 1, unconfirmed.Attempts);
        AssertReceived(accepting, original, 1, completed.Attempts - unconfirmed.Attempts);
        Assert.All(refused.Messages.Concat(accepting.Messages), received =>
            Assert.Equal(original.MessageId, received.MessageId)
        );
    }

    private static ChildHost Worker(
        string connection,
        Uri receiver,
        string name,
        string? operatorToken = null
    )
    {
        var environment = new Dictionary<string, string>
        {
            ["OUTBOX_DEMO_CONNECTION_STRING"] = new NpgsqlConnectionStringBuilder(connection)
            {
                ApplicationName = name,
            }.ConnectionString,
            ["OUTBOX_DEMO_RECEIVER"] = receiver.ToString(),
            ["OUTBOX_DEMO_URL"] = "http://127.0.0.1:0",
            ["OUTBOX_DEMO_LEASE_SECONDS"] = "2",
        };
        if (operatorToken is not null)
            environment["OUTBOX_DEMO_OPERATOR_TOKEN"] = operatorToken;

        return new(typeof(DemoJourneys).Assembly, environment, "--serve", "--worker");
    }

    private async Task<string> DatabaseAsync()
    {
        string connection = await postgres.CreateDatabaseAsync(Token);
        await using var database = ExportDbContext.Create(connection);
        await database.Database.MigrateAsync(Token);
        return connection;
    }

    private static async Task<OutgoingMessage> EnqueueAsync(string connection)
    {
        var message = OutgoingMessage.FromPayload(
            Guid.NewGuid(),
            "exports.render",
            "exports.render",
            1,
            new { ExportRequestId = Guid.NewGuid(), Pages = 3 },
            new JsonSerializerOptions()
        );
        await using var database = ExportDbContext.Create(connection);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        await new PostgresOutbox<ExportDbContext>(database).EnqueueAsync(
            transaction.GetDbTransaction(),
            message,
            Token
        );
        await database.SaveChangesAsync(Token);
        await transaction.CommitAsync(Token);
        return message;
    }

    private static async Task<OutboxMessageRecord> ReadAsync(string connection, Guid id)
    {
        await using var database = ExportDbContext.Create(connection);
        return await database
            .Set<OutboxMessageRecord>()
            .AsNoTracking()
            .SingleAsync(row => row.MessageId == id, Token);
    }

    private static async Task SqlAsync(string connection, string sql)
    {
        await using var database = new NpgsqlConnection(connection);
        await database.OpenAsync(Token);
        await using var command = new NpgsqlCommand(sql, database);
        await command.ExecuteNonQueryAsync(Token);
    }

    private static async Task<bool> ScalarAsync(string connection, string sql)
    {
        await using var database = new NpgsqlConnection(connection);
        await database.OpenAsync(Token);
        await using var command = new NpgsqlCommand(sql, database);
        return await command.ExecuteScalarAsync(Token) is true;
    }

    private static async Task WaitAsync(Func<Task<bool>> observedCondition)
    {
        while (!await observedCondition())
            await Task.Delay(20, Token);
    }

    // Revision advances with each committed claim, completion, failure record and operator retry
    // (Messaging docs/outbox-recovery.md, "Counts, leases and uncertain outcomes"). Attempts and
    // FailureCount count those claims and records. Under load a claim can also time out, or lose
    // its lease before its outcome is written, so these proofs check that every committed
    // transition is accounted for instead of expecting one claim per scripted step. A failure
    // record and a completion each end the claim they were written under, so each owns a claim.
    private static void AssertCommittedTransitions(OutboxMessageRecord record)
    {
        int completions = record.DispatchedAt is null ? 0 : 1;
        Assert.Equal(
            record.Attempts + record.FailureCount + record.RedriveCount + completions,
            record.Revision
        );
        AssertAtLeast(record.FailureCount + completions, record.Attempts);
    }

    private static void AssertAtLeast(long minimum, long actual) =>
        Assert.True(actual >= minimum, $"Expected at least {minimum}, actual {actual}.");

    // A receiver serves one worker phase and stays up after it, so its count is cumulative. Each
    // claim of that phase calls the publisher at most once, which bounds the count from above
    // for good: a cancelled request the receiver records after the phase ended is still one of
    // those claims. Requests the host logged as answered with 503 were recorded, which bounds it
    // from below; a log line lost with a killed host only lowers that bound.
    private static void AssertReceived(
        Receiver receiver,
        OutgoingMessage message,
        long minimum,
        long claims
    )
    {
        var received = receiver.Messages.Where(row => row.MessageId == message.MessageId).ToArray();
        Assert.InRange((long)received.Length, minimum, claims);
        Assert.All(received, row =>
            Assert.True(JsonElement.DeepEquals(message.Payload, row.Payload))
        );
    }

    private static int LoggedRejections(ChildHost host, Guid messageId)
    {
        int rejected = Regex
            .Split(host.Output, "^(?=(?:trce|dbug|info|warn|fail|crit): )", RegexOptions.Multiline)
            .Count(entry =>
                entry.Contains(
                    $"Message {messageId} dispatch attempt failed.",
                    StringComparison.Ordinal
                )
                && entry.Contains(
                    "Response status code does not indicate success: 503",
                    StringComparison.Ordinal
                )
            );
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"Host logged {rejected} rejected publication(s) of message {messageId}."
        );
        return rejected;
    }

    private sealed class Receiver(WebApplication app, Uri endpoint) : IAsyncDisposable
    {
        internal Uri Endpoint => endpoint;
        internal ConcurrentQueue<(Guid MessageId, JsonElement Payload)> Messages { get; } = new();

        internal static async Task<Receiver> StartAsync(int statusCode)
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            var app = builder.Build();
            Receiver? receiver = null;
            app.MapPost("/commands", async (HttpContext context) =>
            {
                using var payload = await JsonDocument.ParseAsync(
                    context.Request.Body,
                    cancellationToken: context.RequestAborted
                );
                receiver!.Messages.Enqueue(
                    (
                        Guid.Parse(context.Request.Headers["X-Message-Id"].ToString()),
                        payload.RootElement.Clone()
                    )
                );
                context.Response.StatusCode = statusCode;
            });
            await app.StartAsync(Token);
            receiver = new(app, new Uri(app.Urls.Single() + "/commands"));
            return receiver;
        }

        public ValueTask DisposeAsync() => app.DisposeAsync();
    }
}
