using System.Data.Common;
using Gloaming.Messaging;
using Gloaming.Messaging.EntityFrameworkCore;

namespace Gloaming.ContextCompositionTests;

internal sealed class NoteHandler(
    TenantInboxDatabase database,
    IOutbox<TenantInboxDatabase> outbox,
    NoteHandling handling
) : EfInboxHandler<TenantInboxDatabase>(database)
{
    protected override async Task HandleAsync(
        IncomingMessage message,
        DbTransaction transaction,
        CancellationToken cancellationToken
    )
    {
        Database.Add(new Note { Id = message.MessageId, TenantKey = message.TenantKey! });
        await outbox.EnqueueAsync(
            transaction,
            new(Guid.NewGuid(), "replies", "handled", 1, message.Payload, message.TenantKey),
            cancellationToken
        );
        if (handling.NextUnsavedFailure is { } unsaved)
        {
            handling.NextUnsavedFailure = null;
            throw unsaved;
        }

        if (handling.Failure is not { } failure)
            return;

        await Database.SaveChangesAsync(cancellationToken);
        throw failure;
    }
}
