using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Tests.Infrastructure;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Time.Testing;

namespace Gloaming.Messaging.SqlServer.IntegrationTests;

// SqlClient reports a command that its token cancelled during the wait as a SqlException, where
// Npgsql throws an OperationCanceledException.
public sealed class PublicationDeadlineTests(SqlServerFixture sqlServer) : SqlServerProof(sqlServer)
{
    [Fact]
    public async Task Publisher_WhoseStatementTheDeadlineCancels_ReachesThePolicyAsATimeout()
    {
        await EnqueueAsync(Message());
        await using var holder = await Harness.BeginAsync();
        await ExecuteAsync(
            "ALTER TABLE billing.invoices SET (LOCK_ESCALATION = TABLE)",
            holder.Transaction
        );
        var clock = new FakeTimeProvider();
        var session = await Harness.OpenAsync();
        Exception? thrown = null;
        var publisher = new RecordingPublisher
        {
            OnPublish = async (_, token) =>
            {
                await using var command = new SqlCommand(
                    "SELECT COUNT(*) FROM billing.invoices",
                    session
                )
                {
                    // SqlClient reports its own timeout as a SqlException too.
                    CommandTimeout = 0,
                };
                thrown = await Record.ExceptionAsync(() => command.ExecuteScalarAsync(token));
                if (thrown is not null)
                    throw thrown;
            },
        };
        Exception? charged = null;
        var policy = new OutboxPolicy<Billing>(failure =>
        {
            charged = failure.Exception;
            return new FailureDecision.RetryAfter(TimeSpan.FromMinutes(5), "slow");
        });
        var dispatcher = Harness.Dispatcher(
            publisher,
            policy,
            new() { LeaseDuration = TimeSpan.FromMinutes(1), RetryDelay = TimeSpan.Zero },
            clock
        );

        var dispatched = dispatcher.DispatchAsync(await Harness.OpenAsync(), 1, Token);
        await Harness.WaitForBlockedSessionAsync(session.ServerProcessId);
        clock.Advance(TimeSpan.FromSeconds(45));

        Assert.Equal(
            new OutboxDispatchResult(0, 1, 0),
            await dispatched.WaitAsync(TimeSpan.FromSeconds(10), Token)
        );
        Assert.IsType<SqlException>(thrown);
        var timedOut = Assert.IsType<TimeoutException>(charged);
        Assert.Same(thrown, timedOut.InnerException);
        Assert.Equal(
            1,
            await CountAsync(
                Harness.OutboxTable,
                "failure_count = 1 AND last_failure_code = 'slow' AND lease_token IS NULL"
            )
        );
    }
}
