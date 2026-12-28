using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Messaging.TestSupport;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using static Gloaming.Messaging.InboxPostgres.Tests.InboxProof;

namespace Gloaming.Messaging.InboxPostgres.Tests;

public sealed class ProcessingTests(PostgreSqlFixture fixture)
{
    // A graceful host stop cancels the token while the handler base's save is blocked in
    // PostgreSQL. The statement is cancelled and the step's transaction rolls back without a
    // failure.
    [Fact]
    public async Task ProcessingStep_CancelledDuringABlockedSave_RollsBackUncharged()
    {
        string connection = await DatabaseAsync(fixture);
        await SqlAsync(
            connection,
            """
            CREATE FUNCTION receiver.hold_handled() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                PERFORM pg_advisory_xact_lock(310044);
                RETURN NEW;
            END; $$;
            CREATE TRIGGER hold_handled BEFORE INSERT ON receiver.handled FOR EACH ROW
                EXECUTE FUNCTION receiver.hold_handled();
            """
        );
        await using var holder = new NpgsqlConnection(connection);
        await holder.OpenAsync(Token);
        await using (var hold = new NpgsqlCommand("SELECT pg_advisory_lock(310044)", holder))
            await hold.ExecuteNonQueryAsync(Token);
        await using var provider = Provider(connection);
        await ReceiveAsync(provider, Message());
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var processing = ProcessAsync(provider, cancel.Token);
        await PostgreSqlSessions.WaitForBlockedAsync(
            connection,
            waitEvent: "advisory",
            cancellationToken: Token
        );
        await cancel.CancelAsync();
        try
        {
            // Npgsql's command timeout also ends this wait, after 30 seconds, and the step reports
            // that as the caller's cancellation. Only a save that took the token ends this soon.
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                processing.WaitAsync(TimeSpan.FromSeconds(10), Token)
            );
        }
        finally
        {
            // Also after a failure, the step ends before its provider is disposed.
            await using var unlock = new NpgsqlCommand("SELECT pg_advisory_unlock(310044)", holder);
            await unlock.ExecuteNonQueryAsync(Token);
            await ((Task)processing).ConfigureAwait(
                ConfigureAwaitOptions.SuppressThrowing
                    | ConfigureAwaitOptions.ContinueOnCapturedContext
            );
        }

        await using (var observer = Context(connection))
        {
            var pending = await observer.Set<InboxRow>().SingleAsync(Token);
            Assert.Null(pending.ProcessedAt);
            Assert.Equal(0, pending.Revision);
            Assert.Equal(0, pending.FailureCount);
            Assert.Empty(await observer.Set<HandledItem>().ToArrayAsync(Token));
        }

        Assert.Equal(InboxProcessingResult.Processed, await ProcessAsync(provider));
        await using var recovered = Context(connection);
        Assert.Single(await recovered.Set<HandledItem>().ToArrayAsync(Token));
        Assert.Equal(0, (await recovered.Set<InboxRow>().SingleAsync(Token)).FailureCount);
    }
}
