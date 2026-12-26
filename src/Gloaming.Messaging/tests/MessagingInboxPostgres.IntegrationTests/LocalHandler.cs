using System.Data.Common;
using System.Text.Json;
using Gloaming.Messaging.EntityFrameworkCore;

namespace Gloaming.Messaging.InboxPostgres.IntegrationTests;

public sealed class LocalHandler(
    InboxConsumer database,
    HandlerScenario scenario,
    IOutbox<InboxConsumer> outbox
) : EfInboxHandler<InboxConsumer>(database)
{
    protected override async Task HandleAsync(
        IncomingMessage message,
        DbTransaction transaction,
        CancellationToken cancellationToken
    )
    {
        scenario.Contexts.Enqueue(Database.ContextId.InstanceId);
        if (scenario.OnHandle is { } callback)
            await callback(Database, message, cancellationToken);
        else
            Database.Add(new HandledItem { Id = message.MessageId, Value = 7 });
        if (scenario.Reply)
            await outbox.EnqueueAsync(
                transaction,
                OutgoingMessage.FromPayload(
                    Guid.NewGuid(),
                    "replies",
                    "handled",
                    1,
                    new { message.MessageId },
                    new JsonSerializerOptions(),
                    message.TenantKey,
                    message.CorrelationId,
                    message.MessageId.ToString()
                ),
                cancellationToken
            );
    }
}
