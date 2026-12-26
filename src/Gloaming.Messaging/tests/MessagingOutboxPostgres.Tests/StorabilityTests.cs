using System.Text.Json;
using Gloaming.Messaging.TestSupport;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using static Gloaming.Messaging.OutboxPostgres.Tests.OutboxProof;

namespace Gloaming.Messaging.OutboxPostgres.Tests;

public sealed class StorabilityTests(PostgreSqlFixture postgres)
{
    // The widest admitted text: 256 code units of three-byte UTF-8, 768 bytes per field.
    [Fact]
    public async Task IdentityText_AtTheLengthLimit_RoundTripsThroughEnqueueAndDispatch()
    {
        string connection = await DatabaseAsync(postgres);
        string widest = Widest(256);
        await EnqueueAsync(
            connection,
            new OutgoingMessage(
                Guid.NewGuid(),
                widest,
                widest,
                1,
                JsonSerializer.SerializeToElement(new { pages = 1 }),
                widest,
                widest,
                widest
            )
        );

        var publisher = new RecordingPublisher();
        await using var dispatcher = Context(connection);
        Assert.Equal(
            OutboxDispatchResult.Published,
            await Dispatcher(dispatcher, publisher).DispatchNextAsync(Token)
        );
        var delivered = Assert.Single(publisher.Messages);
        Assert.Equal(
            [widest, widest, widest, widest, widest],
            [
                delivered.RouteKey,
                delivered.MessageName,
                delivered.TenantKey,
                delivered.CorrelationId,
                delivered.CausationId,
            ]
        );
    }

    // Distinct CJK ideographs, three UTF-8 bytes each, so the value does not compress away.
    private static string Widest(int length) => string.Create(length, 0, (characters, _) =>
        {
            for (int index = 0; index < characters.Length; index++)
                characters[index] = (char)(0x4E00 + (index * 7919 % 20000));
        });
}
