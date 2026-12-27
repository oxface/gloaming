using System.Text.Json;
using Gloaming.Messaging;
using Gloaming.Samples.Wholesale.Inventory.Contracts;
using Gloaming.Samples.Wholesale.Sales.Contracts;

namespace Gloaming.Samples.Wholesale.Sales.ReservationOrders;

// Explicit continuations: a reply or signal runs only the handler bound to the saved name, without
// replaying Start. One definition serves every order, so the handlers hold no state of their own.
internal static class ReservationWorkflow
{
    internal static WorkflowDefinition<StartStockReservationOrder, ReservationState> Define() =>
        new WorkflowBuilder<StartStockReservationOrder, ReservationState>(
            "stock-reservation",
            1,
            new(JsonSerializerDefaults.Web)
        )
            .StartWith(new Start())
            .OnReply<StockReservationDecidedV1>(
                "first-reserved",
                "inventory.reservation-decided",
                1,
                new FirstReserved()
            )
            .OnReply<StockReservationDecidedV1>(
                "second-reserved",
                "inventory.reservation-decided",
                1,
                new SecondReserved()
            )
            .OnReply<StockReservationReleasedV1>(
                "first-released",
                "inventory.reservation-released",
                1,
                new FirstReleased()
            )
            .OnSignal<RetryReservationRelease>("retry-release", new RetryRelease())
            .Build();

    private sealed class Start : IWorkflowStartHandler<StartStockReservationOrder, ReservationState>
    {
        public WorkflowTurn<ReservationState> Handle(
            WorkflowContext context,
            StartStockReservationOrder input
        )
        {
            var state = ReservationState.Create(input);
            return WorkflowTurn.Request(
                state,
                ReservationMessages.Reserve(context, state.First),
                "first-reserved"
            );
        }
    }

    private sealed class FirstReserved
        : IWorkflowReplyHandler<ReservationState, StockReservationDecidedV1>
    {
        public WorkflowTurn<ReservationState> Handle(
            WorkflowContext context,
            ReservationState state,
            StockReservationDecidedV1 reply
        )
        {
            ReservationState.ValidateReservationReply(state.First, reply);

            if (reply.Decision != StockReservationDecision.Reserved)
                return WorkflowTurn.Complete(
                    state with
                    {
                        Status = StockReservationOrderStatus.Declined,
                        Refusal = reply.Decision.ToString(),
                    }
                );

            return WorkflowTurn.Request(
                state with
                {
                    Status = StockReservationOrderStatus.AwaitingSecond,
                },
                ReservationMessages.Reserve(context, state.Second),
                "second-reserved"
            );
        }
    }

    private sealed class SecondReserved
        : IWorkflowReplyHandler<ReservationState, StockReservationDecidedV1>
    {
        public WorkflowTurn<ReservationState> Handle(
            WorkflowContext context,
            ReservationState state,
            StockReservationDecidedV1 reply
        )
        {
            ReservationState.ValidateReservationReply(state.Second, reply);

            if (reply.Decision == StockReservationDecision.Reserved)
                return WorkflowTurn.Complete(
                    state with
                    {
                        Status = StockReservationOrderStatus.Reserved,
                    }
                );

            return WorkflowTurn.Request(
                state with
                {
                    Status = StockReservationOrderStatus.Releasing,
                    Refusal = reply.Decision.ToString(),
                },
                ReservationMessages.Release(context, state.First.ReservationId),
                "first-released"
            );
        }
    }

    private sealed class FirstReleased
        : IWorkflowReplyHandler<ReservationState, StockReservationReleasedV1>
    {
        public WorkflowTurn<ReservationState> Handle(
            WorkflowContext context,
            ReservationState state,
            StockReservationReleasedV1 reply
        )
        {
            ReservationState.ValidateReleaseReply(state.First, reply);

            return reply.Decision == StockReservationReleaseDecision.Released
                ? WorkflowTurn.Complete(
                    state with
                    {
                        Status = StockReservationOrderStatus.Compensated,
                        CompensationRefusal = null,
                    }
                )
                : WorkflowTurn.WaitForInput(
                    state with
                    {
                        Status = StockReservationOrderStatus.NeedsAttention,
                        CompensationRefusal = reply.Decision.ToString(),
                    },
                    "retry-release"
                );
        }
    }

    private sealed class RetryRelease
        : IWorkflowSignalHandler<ReservationState, RetryReservationRelease>
    {
        public WorkflowTurn<ReservationState> Handle(
            WorkflowContext context,
            ReservationState state,
            RetryReservationRelease signal
        ) =>
            WorkflowTurn.Request(
                state with
                {
                    Status = StockReservationOrderStatus.Releasing,
                    CompensationRefusal = null,
                },
                ReservationMessages.Release(context, state.First.ReservationId),
                "first-released"
            );
    }
}
