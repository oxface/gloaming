namespace Gloaming.Samples.Wholesale.Sales.Contracts;

// A read uses the caller's Sales transaction, or one of its own.
public interface IDraftOrderQueries
{
    Task<DraftOrder?> ReadAsync(Guid id, CancellationToken cancellationToken);

    // Count and page share predicates. Use a caller-owned repeatable-read transaction
    // when both statements must observe one snapshot. Results sort by total, then ID.
    Task<DraftOrderPage> SearchAsync(
        SearchDraftOrders request,
        CancellationToken cancellationToken
    );
}
