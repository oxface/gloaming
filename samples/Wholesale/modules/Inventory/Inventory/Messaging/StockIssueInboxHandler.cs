using System.Data.Common;
using Gloaming.ActorIdentity;
using Gloaming.Messaging;
using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Samples.Wholesale.Access.Contracts;
using Gloaming.Samples.Wholesale.Inventory.Contracts;
using Gloaming.Tenancy;

namespace Gloaming.Samples.Wholesale.Inventory.Messaging;

internal sealed class StockIssueInboxHandler(
    InventoryDbContext database,
    AdmittedOrganizations organizations,
    ITenantContextInitializer tenancy,
    IActorContextInitializer actorInitializer,
    InventoryAudit audit,
    InventoryMessageContext metadata,
    IStockPositionCommands commands,
    IOutbox<InventoryDbContext> outbox,
    StockIssueMessages messages
) : EfInboxHandler<InventoryDbContext>(database)
{
    protected override async Task HandleAsync(
        IncomingMessage message,
        DbTransaction transaction,
        CancellationToken cancellationToken
    )
    {
        var command = StockIssueMessageAdmission.Validate(message, organizations);
        tenancy.Initialize(TenantContext.ForTenant(new TenantId(message.TenantKey!)));
        // Receiver-owned identity; wire correlation and causation do not establish a human initiator.
        actorInitializer.Initialize(
            new ActorContext(Actor.System(new ActorId("inventory.stock-issue-worker")))
        );
        metadata.Initialize(message);

        var result = await commands.IssueAsync(
            new(
                command.StockPositionId,
                command.ExpectedVersion,
                [new StockIssue(command.Quantity)]
            ),
            cancellationToken
        );
        if (result is StockPositionChangeResult.Changed accepted)
        {
            audit.StockIssued(command.StockPositionId, accepted.Proposed.Version, command.Quantity);
            // Only an admitted workflow command receives a reply; the inbox commit includes it.
            await outbox.EnqueueAsync(
                transaction,
                messages.StockIssueRecorded(accepted.Proposed, command.Quantity),
                cancellationToken
            );
            return;
        }

        var reason = result switch
        {
            StockPositionChangeResult.NotFound => StockIssueDeclineReason.NotFound,
            StockPositionChangeResult.Conflict => StockIssueDeclineReason.Conflict,
            StockPositionChangeResult.InsufficientStock =>
                StockIssueDeclineReason.InsufficientStock,
            _ => throw new InvalidOperationException("Unknown stock issue decision."),
        };
        var shortage = result as StockPositionChangeResult.InsufficientStock;
        await outbox.EnqueueAsync(
            transaction,
            messages.StockIssueDeclined(command, reason, shortage?.Available, shortage?.Requested),
            cancellationToken
        );
    }
}
