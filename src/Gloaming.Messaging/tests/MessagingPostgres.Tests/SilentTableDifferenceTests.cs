using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.Messaging.Postgres.Tests;

// Why the verification exists: without its claim index the outbox only gets slower, so nothing but
// the verification reports it. PostgresWorkflowVerificationTests has the same proof for a workflow
// table.
public sealed class SilentTableDifferenceTests(PostgreSqlFixture postgres)
    : StorageSuite<SilentTableDifferenceTests.Billing>
{
    // The store key: a plain type, since no context exists.
    public sealed class Billing;

    [Fact]
    public async Task OutboxWithoutItsClaimIndex_WhereEveryStoreCallSucceeds_FailsVerification()
    {
        await using var harness = await NpgsqlHarness<Billing>.CreateAsync(postgres);
        await PostgresMessagingSchema.VerifyOutboxTableAsync(
            harness.Reads,
            PostgresBilling.Outbox,
            Token
        );
        await using (var drop = harness.Reads.CreateCommand())
        {
            drop.CommandText = """
                DO $$ BEGIN
                    EXECUTE (SELECT 'DROP INDEX ' || indexrelid::regclass FROM pg_index
                        WHERE indrelid = 'billing.outbox'::regclass
                            AND pg_get_indexdef(indexrelid) LIKE '%(available_at,%');
                END $$
                """;
            await drop.ExecuteNonQueryAsync(Token);
        }

        var message = Message();
        await EnqueueCommittedAsync(harness, message);
        var publisher = new RecordingPublisher();
        await using var connection = await harness.DispatchConnectionAsync();
        Assert.Equal(
            new OutboxDispatchResult(1, 0, 0),
            await harness.Dispatcher(publisher).DispatchAsync(connection, 1, Token)
        );
        Assert.Equal(message.MessageId, Assert.Single(publisher.Messages).MessageId);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            PostgresMessagingSchema.VerifyOutboxTableAsync(
                harness.Reads,
                PostgresBilling.Outbox,
                Token
            )
        );
        Assert.Contains("available_at", failure.Message, StringComparison.Ordinal);
    }
}
