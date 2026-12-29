using Gloaming.EventSourcing;
using Gloaming.Samples.Wholesale.Inventory.Contracts;

namespace Gloaming.Samples.Wholesale.Inventory.StockPositions;

// Direct commands stage business facts only. Workflow replies belong to the admitted command.
internal sealed class StockPositionCommands(IEventStore<StockPositionAggregate> store)
    : IStockPositionCommands
{
    public async Task<StockPositionChangeResult> OpenAsync(
        OpenStockPosition request,
        CancellationToken cancellationToken
    )
    {
        StockPositionAggregate.Validate(request);

        try
        {
            var aggregate = await store.GetForWritingAsync(
                request.Id,
                request.ExpectedVersion,
                cancellationToken
            );
            aggregate ??= StockPositionAggregate.Create(request);
            var recordedAt = (await store.AppendAsync(aggregate, cancellationToken)).RecordedAt;
            return new StockPositionChangeResult.Changed(
                aggregate.State!.ToHistory(aggregate.Id, aggregate.Version, recordedAt)
            );
        }
        catch (StreamVersionMismatchException)
        {
            return new StockPositionChangeResult.Conflict();
        }
    }

    public async Task<StockPositionChangeResult> ReceiveAsync(
        ReceiveStock request,
        CancellationToken cancellationToken
    )
    {
        StockPositionAggregate.Validate(request);

        try
        {
            var aggregate = await store.GetForWritingAsync(
                request.Id,
                request.ExpectedVersion,
                cancellationToken
            );
            if (aggregate is null)
                return new StockPositionChangeResult.NotFound();

            aggregate.Receive(request.Receipts);
            var recordedAt = (await store.AppendAsync(aggregate, cancellationToken)).RecordedAt;
            return new StockPositionChangeResult.Changed(
                aggregate.State!.ToHistory(aggregate.Id, aggregate.Version, recordedAt)
            );
        }
        catch (StreamVersionMismatchException)
        {
            return new StockPositionChangeResult.Conflict();
        }
    }

    public async Task<StockPositionChangeResult> IssueAsync(
        IssueStock request,
        CancellationToken cancellationToken
    )
    {
        StockPositionAggregate.Validate(request);

        try
        {
            var aggregate = await store.GetForWritingAsync(
                request.Id,
                request.ExpectedVersion,
                cancellationToken
            );
            if (aggregate is null)
                return new StockPositionChangeResult.NotFound();

            if (!aggregate.TryIssue(request.Issues, out decimal requested))
                return new StockPositionChangeResult.InsufficientStock(
                    aggregate.State!.Available,
                    requested
                );

            var recordedAt = (await store.AppendAsync(aggregate, cancellationToken)).RecordedAt;
            return new StockPositionChangeResult.Changed(
                aggregate.State!.ToHistory(aggregate.Id, aggregate.Version, recordedAt)
            );
        }
        catch (StreamVersionMismatchException)
        {
            return new StockPositionChangeResult.Conflict();
        }
    }
}
