using Gloaming.Messaging.TestSupport;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using static Gloaming.Messaging.InboxPostgres.Tests.InboxProof;

namespace Gloaming.Messaging.InboxPostgres.Tests;

// Which of several receipts processed at the same time a retention batch deletes.
public sealed class RetentionTests(PostgreSqlFixture postgres)
{
    [Fact]
    public async Task InboxRetentionBatch_WithEqualProcessedTimes_DeletesInUuidOrderUpToTheBatchSize()
    {
        string connection = await DatabaseAsync(postgres);
        await using var provider = Provider(connection);
        Guid[] ids =
        [
            Guid.Parse("00000000-0000-0000-0000-000000000001"),
            Guid.Parse("00000000-0000-0000-0000-000000000002"),
            Guid.Parse("ffffffff-0000-0000-0000-000000000001"),
        ];
        foreach (Guid id in ids.Reverse())
            await ReceiveAsync(provider, Message(id));

        await SqlAsync(connection, "UPDATE receiver.inbox SET processed_at = '2020-01-01Z'");
        await using var database = Context(connection);
        Assert.Equal(
            2,
            await database.DeleteProcessedAsync(
                "render",
                "exports",
                Cutoff.ToOffset(TimeSpan.FromHours(3)),
                2,
                Token
            )
        );
        Assert.Equal(
            ids[2],
            (await database.Set<InboxRow>().AsNoTracking().SingleAsync(Token)).MessageId
        );
        Assert.Equal(1, await database.DeleteProcessedAsync("render", "exports", Cutoff, 2, Token));
        Assert.Equal(0, await database.DeleteProcessedAsync("render", "exports", Cutoff, 2, Token));
    }
}
