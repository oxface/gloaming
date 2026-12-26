namespace Gloaming.Samples.Wholesale.Inventory.Contracts;

// Staging changes the caller's native context only. Staged is not committed success.
public interface IStockPositionCommands
{
    Task<StockPositionChangeResult> OpenAsync(
        OpenStockPosition request,
        CancellationToken cancellationToken
    );
    Task<StockPositionChangeResult> ReceiveAsync(
        ReceiveStock request,
        CancellationToken cancellationToken
    );
    Task<StockPositionChangeResult> IssueAsync(
        IssueStock request,
        CancellationToken cancellationToken
    );
}
