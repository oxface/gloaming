using System.Data.Common;
using Gloaming.ActorIdentity;
using Gloaming.Messaging;
using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Samples.Wholesale.Access.Contracts;
using Gloaming.Samples.Wholesale.Inventory.Contracts;
using Gloaming.Samples.Wholesale.Sales.Contracts;
using Gloaming.Tenancy;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Samples.Wholesale.Sales.StockIssues;

internal sealed class StockIssueReplyHandler(
    AdmittedOrganizations organizations,
    SalesDbContext database,
    ITenantContextInitializer tenancy,
    IActorContextInitializer actor
) : EfInboxHandler<SalesDbContext>(database)
{
    protected override async Task HandleAsync(
        IncomingMessage message,
        DbTransaction transaction,
        CancellationToken cancellationToken
    )
    {
        var reply = StockIssueReplyAdmission.Decode(message, organizations);
        tenancy.Initialize(TenantContext.ForTenant(new TenantId(message.TenantKey!)));
        actor.Initialize(new ActorContext(Actor.System(new ActorId("sales.stock-issue-worker"))));

        Guid requestId = Guid.Parse(message.CorrelationId!);
        var progress = await Database
            .Set<StockIssueRequestRow>()
            .SingleOrDefaultAsync(row => row.Id == requestId, cancellationToken)
            ?? throw new InvalidDataException(
                "The stock reply does not identify an admitted Sales request."
            );
        if (progress.CommandMessageId != Guid.Parse(message.CausationId!))
            throw new InvalidDataException(
                "The stock reply does not identify this request's command."
            );

        StockIssueOutcome outcome = reply switch
        {
            StockIssueRecordedV1 recorded
                when recorded.StockPositionId == progress.StockPositionId
                    && recorded.IssuedQuantity == progress.Quantity
                    && recorded.Version == checked(progress.ExpectedStockVersion + 1) => new(
                recorded.Version,
                recorded.RemainingQuantity,
                StockIssueRequestRow.AtDatabasePrecision(recorded.RecordedAt),
                null,
                null,
                null
            ),
            StockIssueDeclinedV1 declined
                when declined.StockPositionId == progress.StockPositionId
                    && declined.ExpectedVersion == progress.ExpectedStockVersion
                    && (declined.Requested is null || declined.Requested == progress.Quantity) =>
                new(
                    null,
                    null,
                    null,
                    declined.Reason switch
                    {
                        StockIssueDeclineReason.NotFound => StockIssueRefusal.NotFound,
                        StockIssueDeclineReason.Conflict => StockIssueRefusal.Conflict,
                        StockIssueDeclineReason.InsufficientStock =>
                            StockIssueRefusal.InsufficientStock,
                        _ => throw new InvalidDataException("Unknown stock refusal."),
                    },
                    declined.Available,
                    declined.Requested
                ),
            _ => throw new InvalidDataException(
                "The stock reply does not match the requested decision."
            ),
        };
        progress.Resolve(outcome);
        // The handler base saves, the step marks the delivery processed and the processing
        // delegate commits. A concurrency failure rolls the save back to the step's savepoint;
        // the step records the failure, the delegate commits that record, and a later step
        // retries from current state in a fresh processing scope.
    }
}
