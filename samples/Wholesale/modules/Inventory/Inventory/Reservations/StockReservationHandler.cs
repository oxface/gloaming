using System.Data.Common;
using System.Diagnostics;
using System.Text.Json;
using Gloaming.ActorIdentity;
using Gloaming.EventSourcing;
using Gloaming.Messaging;
using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Samples.Wholesale.Access.Contracts;
using Gloaming.Samples.Wholesale.Inventory.Contracts;
using Gloaming.Samples.Wholesale.Inventory.StockPositions;
using Gloaming.Tenancy;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Samples.Wholesale.Inventory.Reservations;

internal sealed class StockReservationHandler(
    AdmittedOrganizations organizations,
    InventoryDbContext database,
    IEventStore<StockPositionAggregate> store,
    IOutbox<InventoryDbContext> outbox,
    ITenantContextInitializer tenancy,
    IActorContextInitializer actor
) : EfInboxHandler<InventoryDbContext>(database)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    protected override async Task HandleAsync(
        IncomingMessage message,
        DbTransaction transaction,
        CancellationToken cancellationToken
    )
    {
        var command = StockReservationAdmission.Decode(message, organizations);
        tenancy.Initialize(TenantContext.ForTenant(new TenantId(message.TenantKey!)));
        actor.Initialize(
            new ActorContext(Actor.System(new ActorId("inventory.reservation-worker")))
        );

        switch (command)
        {
            case ReserveStockV1 reserve:
                var outcome = await ReserveAsync(reserve, cancellationToken);
                await ReplyAsync(
                    transaction,
                    message,
                    "inventory.reservation-decided",
                    outcome,
                    cancellationToken
                );
                break;
            case ReleaseStockReservationV1 release:
                var decision = await ReleaseAsync(release.ReservationId, cancellationToken);
                await ReplyAsync(
                    transaction,
                    message,
                    "inventory.reservation-released",
                    new StockReservationReleasedV1(release.ReservationId, decision),
                    cancellationToken
                );
                break;
        }
    }

    private async Task<StockReservationDecidedV1> ReserveAsync(
        ReserveStockV1 command,
        CancellationToken token
    )
    {
        var existing = await Database
            .Set<StockReservation>()
            .SingleOrDefaultAsync(row => row.Id == command.ReservationId, token);
        if (existing is not null)
        {
            existing.ValidateRetry(command);
            return existing.Outcome();
        }

        StockReservationDecision decision;
        try
        {
            var stock = await store.GetForWritingAsync(
                command.StockPositionId,
                command.ExpectedVersion,
                token
            );
            if (stock is null)
                decision = StockReservationDecision.NotFound;
            else if (!stock.TryReserve(command.ReservationId, command.Quantity))
                decision = StockReservationDecision.InsufficientStock;
            else
            {
                await store.AppendAsync(stock, token);
                decision = StockReservationDecision.Reserved;
            }
        }
        catch (StreamVersionMismatchException)
        {
            // Only a stale loaded version is a business refusal. A save race escapes to the
            // inbox processor, which rolls back and retries the entire attempt in a fresh scope.
            decision = StockReservationDecision.Conflict;
        }

        var reservation = StockReservation.Create(
            Database.RequiredOrganizationKey,
            command,
            decision
        );
        Database.Add(reservation);
        return reservation.Outcome();
    }

    private async Task<StockReservationReleaseDecision> ReleaseAsync(
        Guid id,
        CancellationToken token
    )
    {
        var reservation = await Database
            .Set<StockReservation>()
            .SingleOrDefaultAsync(row => row.Id == id, token);
        if (reservation is null)
            return StockReservationReleaseDecision.ReservationNotFound;

        if (reservation.Released || reservation.Decision != StockReservationDecision.Reserved)
            return StockReservationReleaseDecision.Released;

        // Compensation uses the current version; intervening receipts/issues are preserved.
        var stock = await store.GetForWritingAsync(
            reservation.StockPositionId,
            cancellationToken: token
        );
        if (stock is null)
            return StockReservationReleaseDecision.StockPositionNotFound;

        stock.Release(reservation.Id, reservation.Quantity);
        await store.AppendAsync(stock, token);
        reservation.Release();
        return StockReservationReleaseDecision.Released;
    }

    private Task ReplyAsync<TPayload>(
        DbTransaction transaction,
        IncomingMessage cause,
        string name,
        TPayload payload,
        CancellationToken cancellationToken
    )
        where TPayload : notnull =>
        outbox.EnqueueAsync(
            transaction,
            OutgoingMessage.FromPayload(
                Guid.NewGuid(),
                "inventory.reservation-outcomes",
                name,
                1,
                payload,
                Json,
                cause.TenantKey,
                cause.CorrelationId,
                cause.MessageId.ToString("D"),
                Activity.Current?.Id,
                Activity.Current?.TraceStateString
            ),
            cancellationToken
        );
}
