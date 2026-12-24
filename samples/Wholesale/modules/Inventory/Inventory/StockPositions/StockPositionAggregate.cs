using Gloaming.EventSourcing;
using Gloaming.Samples.Wholesale.Inventory.Contracts;

namespace Gloaming.Samples.Wholesale.Inventory.StockPositions;

internal sealed class StockPositionAggregate
    : EventSourcedAggregate<StockPositionState, IStockPositionEvent>
{
    private StockPositionAggregate(Guid id, long version, StockPositionState? state)
        : base(id, version, state) { }

    internal static StockPositionAggregate Create(OpenStockPosition request)
    {
        var aggregate = new StockPositionAggregate(request.Id, 0, null);
        aggregate.Open(request.StockItemId, request.StockingLocationId, request.BaseUnitCode);
        return aggregate;
    }

    internal static StockPositionAggregate FromState(
        Guid id,
        long version,
        StockPositionState state
    ) => new(id, version, state);

    // History already happened: it is applied without asking today's rules again.
    internal static StockPositionAggregate FromHistory(
        Guid id,
        long version,
        IEnumerable<IStockPositionEvent> events
    ) => new(id, version, Apply(null, events));

    // The input rules are static so that a command can refuse its input before it loads. A
    // decision asks the rules of its own values again, so no caller can record what they refuse.
    internal static void Validate(OpenStockPosition request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentOutOfRangeException.ThrowIfEqual(request.Id, Guid.Empty);
        ArgumentOutOfRangeException.ThrowIfNotEqual(request.ExpectedVersion, 0);
        Validate(request.StockItemId, request.StockingLocationId, request.BaseUnitCode);
    }

    internal static void Validate(ReceiveStock request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentOutOfRangeException.ThrowIfEqual(request.Id, Guid.Empty);
        ArgumentOutOfRangeException.ThrowIfLessThan(request.ExpectedVersion, 1);
        Validate(request.Receipts);
    }

    internal static void Validate(IssueStock request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentOutOfRangeException.ThrowIfEqual(request.Id, Guid.Empty);
        ArgumentOutOfRangeException.ThrowIfLessThan(request.ExpectedVersion, 1);
        Validate(request.Issues);
    }

    internal void Open(Guid stockItemId, Guid stockingLocationId, string baseUnitCode)
    {
        if (State is not null)
            throw new InvalidOperationException("The stock position is already open.");

        Validate(stockItemId, stockingLocationId, baseUnitCode);

        ApplyChanges([new StockPositionOpened(stockItemId, stockingLocationId, baseUnitCode)]);
    }

    internal void Receive(IReadOnlyList<StockReceipt> receipts)
    {
        RequireOpen();
        Validate(receipts);

        ApplyChanges(
            receipts
                .Select(receipt =>
                    (IStockPositionEvent)
                        new StockPositionReceived(receipt.Quantity, receipt.DeliveryReference)
                )
                .ToArray()
        );
    }

    internal bool TryIssue(IReadOnlyList<StockIssue> issues, out decimal requested)
    {
        var state = RequireOpen();
        Validate(issues);

        // The whole batch is issued or none of it.
        requested = issues.Sum(issue => issue.Quantity);
        if (requested > state.Available)
            return false;

        ApplyChanges(
            issues
                .Select(issue => (IStockPositionEvent)new StockPositionIssued(issue.Quantity))
                .ToArray()
        );
        return true;
    }

    internal bool TryReserve(Guid reservationId, decimal quantity)
    {
        var state = RequireOpen();
        if (quantity > state.Available)
            return false;

        if (reservationId == Guid.Empty || quantity <= 0)
            throw new InvalidOperationException(
                "A reservation needs an identity and a quantity above zero."
            );

        ApplyChanges([new StockPositionReserved(reservationId, quantity)]);
        return true;
    }

    internal void Release(Guid reservationId, decimal quantity)
    {
        var state = RequireOpen();
        if (reservationId == Guid.Empty || quantity <= 0 || quantity > state.Reserved)
            throw new InvalidOperationException(
                "A release needs a reservation identity and a quantity of the reserved stock."
            );

        ApplyChanges([new StockPositionReservationReleased(reservationId, quantity)]);
    }

    private static void Validate(Guid stockItemId, Guid stockingLocationId, string baseUnitCode)
    {
        ArgumentOutOfRangeException.ThrowIfEqual(stockItemId, Guid.Empty);
        ArgumentOutOfRangeException.ThrowIfEqual(stockingLocationId, Guid.Empty);
        ArgumentException.ThrowIfNullOrWhiteSpace(baseUnitCode);
    }

    private static void Validate(IReadOnlyList<StockReceipt> receipts)
    {
        ArgumentNullException.ThrowIfNull(receipts);
        ArgumentOutOfRangeException.ThrowIfLessThan(receipts.Count, 1);
        foreach (var receipt in receipts)
        {
            ArgumentNullException.ThrowIfNull(receipt);
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(receipt.Quantity, 0);
        }
    }

    private static void Validate(IReadOnlyList<StockIssue> issues)
    {
        ArgumentNullException.ThrowIfNull(issues);
        ArgumentOutOfRangeException.ThrowIfLessThan(issues.Count, 1);
        foreach (var issue in issues)
        {
            ArgumentNullException.ThrowIfNull(issue);
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(issue.Quantity, 0);
        }
    }

    private StockPositionState RequireOpen() =>
        State ?? throw new InvalidOperationException("The stock position must be open.");

    protected override void ValidateCandidate(StockPositionState candidate)
    {
        if (candidate.OnHand < 0 || candidate.Reserved < 0 || candidate.Available < 0)
            throw new InvalidOperationException(
                "The stock position would have a negative on-hand, reserved or available quantity."
            );
    }

    // Raise it with every change to what the state means or to how Evolve computes it.
    internal const int StateDefinition = 1;

    protected override StockPositionState Evolve(
        StockPositionState? state,
        IReadOnlyList<IStockPositionEvent> events
    ) => Apply(state, events);

    // Refuses only what cannot be applied. The rules of a new decision belong to the decisions.
    private static StockPositionState Apply(
        StockPositionState? state,
        IEnumerable<IStockPositionEvent> events
    )
    {
        foreach (IStockPositionEvent @event in events)
            state = @event switch
            {
                StockPositionOpened opened when state is null => new StockPositionState(
                    opened.StockItemId,
                    opened.StockingLocationId,
                    opened.BaseUnitCode,
                    0,
                    null
                ),
                StockPositionReceived received when state is not null => state with
                {
                    OnHand = state.OnHand + received.Quantity,
                    LatestDeliveryReference = received.DeliveryReference,
                },
                StockPositionIssued issued when state is not null => state with
                {
                    OnHand = state.OnHand - issued.Quantity,
                },
                StockPositionReserved reserved when state is not null => state with
                {
                    Reserved = state.Reserved + reserved.Quantity,
                },
                StockPositionReservationReleased released when state is not null => state with
                {
                    Reserved = state.Reserved - released.Quantity,
                },
                _ => throw new InvalidOperationException("Invalid stock-position event sequence."),
            };
        return state
            ?? throw new InvalidOperationException("The stock position has not been opened.");
    }
}
