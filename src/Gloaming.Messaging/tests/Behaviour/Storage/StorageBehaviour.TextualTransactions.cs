namespace Gloaming.Messaging.StorageBehaviour;

// A transaction that the caller began with SQL text, on the connection it hands to the dispatcher.
public abstract partial class StorageBehaviour<TStore>
{
    // Where the dispatcher's own transactions nested inside the caller's, a message would be
    // published while its claim and completion could still roll back.
    [Fact]
    public async Task OutboxDispatch_InsideATransactionBegunAsText_IsRejectedAndKeepsTheCallersWork()
    {
        await using var harness = await HarnessAsync();
        await EnqueueCommittedAsync(harness, Message());
        var publisher = new RecordingPublisher();
        var connection = await harness.DispatchConnectionAsync();
        await RunAsync("BEGIN TRANSACTION");
        await RunAsync($"UPDATE {harness.OutboxTable} SET correlation_id = 'caller'");

        await Assert.ThrowsAsync(harness.TextualTransactionRefusal, () =>
            harness.Dispatcher(publisher).DispatchNextAsync(connection, Token)
        );

        await RunAsync("COMMIT");
        Assert.Empty(publisher.Messages);
        Assert.Equal(
            1L,
            await CountAsync(
                harness,
                harness.OutboxTable,
                "correlation_id = 'caller' AND attempts = 0 AND lease_token IS NULL AND dispatched_at IS NULL"
            )
        );

        async Task RunAsync(string sql)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            await command.ExecuteNonQueryAsync(Token);
        }
    }
}
