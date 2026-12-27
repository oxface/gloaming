using System.Data.Common;
using Gloaming.Messaging.EntityFrameworkCore;

namespace Gloaming.Messaging.InboxPostgres.Tests;

public sealed class LocalHandler(InboxConsumer database, HandlerScenario scenario)
    : EfInboxHandler<InboxConsumer>(database)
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
    }
}
