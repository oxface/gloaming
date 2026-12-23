using System.Text.Json;
using Gloaming.Messaging;
using Gloaming.Samples.Wholesale.Inventory;
using Gloaming.Samples.Wholesale.Inventory.Contracts;
using Gloaming.Samples.Wholesale.Inventory.StockPositions;
using Gloaming.Samples.Wholesale.Sales;
using Gloaming.Samples.Wholesale.Sales.Contracts;
using Gloaming.Samples.Wholesale.Worker.Broker;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Samples.Wholesale.IntegrationTests.Reservations.Broker;

internal sealed class ReservationProof(WorkflowProof workflow) : IAsyncDisposable
{
    internal WorkflowProof Workflow => workflow;

    internal async Task<StockReservationOrder> StartAsync(
        StartStockReservationOrder request,
        CancellationToken token,
        string organization = WorkflowProof.Alpha
    )
    {
        await using var scope = workflow.Scope(organization, actor: true);
        return await scope
            .ServiceProvider.GetRequiredService<IStockReservationOrders>()
            .StartAsync(request, token);
    }

    internal async Task<StockReservationOrder?> ReadAsync(
        Guid id,
        CancellationToken token,
        string organization = WorkflowProof.Alpha
    )
    {
        await using var scope = workflow.Scope(organization);
        return await scope
            .ServiceProvider.GetRequiredService<IStockReservationOrders>()
            .ReadAsync(id, token);
    }

    internal async Task<StockReservationOrder> RetryAsync(
        Guid id,
        CancellationToken token,
        Guid? operationId = null
    )
    {
        await using var scope = workflow.Scope(actor: true);
        return await scope
            .ServiceProvider.GetRequiredService<IStockReservationOrders>()
            .RetryCompensationAsync(id, operationId ?? Guid.NewGuid(), token);
    }

    internal async Task<StockPositionHistory> StockAsync(
        Guid id,
        CancellationToken token,
        bool history = false
    )
    {
        await using var scope = workflow.Scope();
        return (
            history
                ? await scope
                    .ServiceProvider.GetRequiredService<StockPositionHistoryReader>()
                    .ReadCurrentAsync(id, token)
                : await scope
                    .ServiceProvider.GetRequiredService<IStockPositionQueries>()
                    .ReadCurrentAsync(id, token)
        )!;
    }

    internal async Task<IncomingMessage> StepAsync(CancellationToken token, bool release = false)
    {
        await SendCommandAsync(token, release);
        return await ReplyAsync(token);
    }

    internal async Task SendCommandAsync(CancellationToken token, bool release = false)
    {
        Assert.Equal(
            OutboxDispatchResult.Published,
            await workflow.DispatchAsync<SalesDbContext>(token)
        );
        var scopes = workflow.Services.GetRequiredService<IServiceScopeFactory>();
        Assert.True(
            release
                ? await workflow.Broker.ReceiveReleaseAsync(scopes, token)
                : await workflow.Broker.ReceiveReservationAsync(scopes, token)
        );
        Assert.Equal(
            InboxProcessingResult.Processed,
            await workflow.ProcessAsync<InventoryDbContext>(
                StockReservationAdmission.Subscription,
                token
            )
        );
    }

    internal async Task<IncomingMessage> PendingReplyAsync(CancellationToken token)
    {
        await using var scope = workflow.Scope();
        var record = await scope
            .ServiceProvider.GetRequiredService<InventoryDbContext>()
            .OutboxRows(WorkflowProof.Alpha)
            .SingleAsync(row => row.DispatchedAt == null, token);
        return new(
            record.MessageId,
            "inventory",
            record.MessageName,
            record.SchemaVersion,
            record.Payload,
            record.TenantKey,
            record.CorrelationId,
            record.CausationId
        );
    }

    internal async Task<IncomingMessage> ReplyAsync(CancellationToken token)
    {
        var message = await PendingReplyAsync(token);
        Assert.Equal(
            OutboxDispatchResult.Published,
            await workflow.DispatchAsync<InventoryDbContext>(token)
        );
        Assert.True(
            await workflow.Broker.ReceiveReservationReplyAsync(
                workflow.Services.GetRequiredService<IServiceScopeFactory>(),
                token
            )
        );
        Assert.Equal(
            InboxProcessingResult.Processed,
            await workflow.ProcessAsync<SalesDbContext>(
                StockReservationReplyAdmission.Subscription,
                token
            )
        );
        return message;
    }

    // An Inventory outcome for the order's first line, without an Inventory decision behind it.
    internal async Task<IncomingMessage> FirstOutcomeAsync(
        Guid order,
        StockReservationDecision decision,
        CancellationToken token,
        Guid? messageId = null,
        string organization = WorkflowProof.Alpha
    )
    {
        await using var scope = workflow.Scope(organization);
        string correlation = order.ToString("D");
        var command = await scope
            .ServiceProvider.GetRequiredService<SalesDbContext>()
            .OutboxRows(organization)
            .SingleAsync(row => row.CorrelationId == correlation, token);
        var reserve = command.Payload.Deserialize<ReserveStockV1>(WorkflowProof.Json)!;
        return new(
            messageId ?? Guid.NewGuid(),
            "inventory",
            "inventory.reservation-decided",
            1,
            JsonSerializer.SerializeToElement(
                new StockReservationDecidedV1(
                    reserve.ReservationId,
                    reserve.StockPositionId,
                    reserve.ExpectedVersion,
                    reserve.Quantity,
                    decision
                ),
                WorkflowProof.Json
            ),
            command.TenantKey,
            correlation,
            command.MessageId.ToString("D")
        );
    }

    internal Task PublishOutcomeAsync(IncomingMessage message, CancellationToken token) =>
        workflow.Broker.PublishReplyAsync(
            new(
                message.MessageId,
                "inventory.reservation-outcomes",
                message.MessageName,
                message.SchemaVersion,
                message.Payload,
                message.TenantKey,
                message.CorrelationId,
                message.CausationId
            ),
            token
        );

    internal async Task<ReserveStockV1> PendingReserveAsync(CancellationToken token)
    {
        await using var scope = workflow.Scope();
        var record = await scope
            .ServiceProvider.GetRequiredService<SalesDbContext>()
            .OutboxRows(WorkflowProof.Alpha)
            .SingleAsync(row => row.DispatchedAt == null, token);
        return record.Payload.Deserialize<ReserveStockV1>(WorkflowProof.Json)!;
    }

    internal async Task EnqueueAsync<TPayload>(
        string name,
        TPayload payload,
        Guid correlation,
        CancellationToken token
    )
        where TPayload : notnull
    {
        await using var scope = workflow.Scope();
        var database = scope.ServiceProvider.GetRequiredService<SalesDbContext>();
        await using var transaction = await database.Database.BeginTransactionAsync(token);
        await scope
            .ServiceProvider.GetRequiredService<IOutbox<SalesDbContext>>()
            .EnqueueAsync(
                transaction.GetDbTransaction(),
                OutgoingMessage.FromPayload(
                    Guid.NewGuid(),
                    name,
                    name,
                    1,
                    payload,
                    WorkflowProof.Json,
                    WorkflowProof.Alpha,
                    correlation.ToString("D"),
                    Guid.NewGuid().ToString("D")
                ),
                token
            );
        await database.SaveChangesAsync(token);
        await transaction.CommitAsync(token);
    }

    internal async Task IntakeAsync<TDatabase>(
        string subscription,
        IncomingMessage message,
        CancellationToken token
    )
        where TDatabase : DbContext
    {
        // Focused negative/race tests deliberately bypass broker admission, retaining handler checks.
        await using var scope = workflow.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<TDatabase>();
        await using var transaction = await database.Database.BeginTransactionAsync(token);
        await scope
            .ServiceProvider.GetRequiredService<IInbox<TDatabase>>()
            .ReceiveAsync(transaction.GetDbTransaction(), subscription, message, token);
        await transaction.CommitAsync(token);
    }

    internal static IncomingMessage Redelivery(
        IncomingMessage original,
        Guid? cause = null,
        object? payload = null
    ) =>
        new(
            Guid.NewGuid(),
            original.ProducerKey,
            original.MessageName,
            original.SchemaVersion,
            payload is null
                ? original.Payload
                : JsonSerializer.SerializeToElement(payload, WorkflowProof.Json),
            original.TenantKey,
            original.CorrelationId,
            cause?.ToString("D") ?? original.CausationId
        );

    public ValueTask DisposeAsync() => workflow.DisposeAsync();
}
