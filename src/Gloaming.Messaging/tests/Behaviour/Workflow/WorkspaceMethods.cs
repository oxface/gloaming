using System.Text.Json;
using Gloaming.Messaging.TestSupport;

namespace Gloaming.Messaging.WorkflowBehaviour;

// Tenantless ordinary application: an existing resource takes an inspection branch and is never released.
public sealed class WorkspaceMethods
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public List<string> Invocations { get; } = [];
    internal bool ThrowAfterCandidateMutation { get; set; }
    public bool PauseAtStart { get; set; }
    public Action? DuringStart { get; set; }
    public Action? DuringCreated { get; set; }

    public WorkflowDefinition<SetupWorkspace, WorkspaceState> Define(
        int version = 1,
        string type = "workspace"
    ) =>
        new WorkflowBuilder<SetupWorkspace, WorkspaceState>(type, version, Json)
            .StartWith(new StartHandler<SetupWorkspace, WorkspaceState>(Start))
            .OnReply<ResourceReply>(
                "created",
                "resource.created",
                1,
                new ReplyHandler<WorkspaceState, ResourceReply>(Created)
            )
            .OnReply<ResourceReply>(
                "inspected",
                "resource.inspected",
                1,
                new ReplyHandler<WorkspaceState, ResourceReply>(Inspected)
            )
            .OnReply<ResourceReply>(
                "activated",
                "resource.activated",
                1,
                new ReplyHandler<WorkspaceState, ResourceReply>(Activated)
            )
            .OnReply<ResourceReply>(
                "released",
                "resource.released",
                1,
                new ReplyHandler<WorkspaceState, ResourceReply>(Released)
            )
            .OnSignal<RetryRelease>(
                "retry-release",
                new SignalHandler<WorkspaceState, RetryRelease>(Retry)
            )
            .Build();

    private WorkflowTurn<WorkspaceState> Start(WorkflowContext context, SetupWorkspace input)
    {
        Invocations.Add("start");
        DuringStart?.Invoke();
        var state = new WorkspaceState(
            input.ExistingResource ?? Guid.NewGuid(),
            input.ExistingResource is null,
            "pending"
        );
        if (PauseAtStart)
            return WorkflowTurn.WaitForInput(state, "retry-release");

        return Request(
            context,
            state,
            state.Created ? "create" : "inspect",
            state.Created ? "created" : "inspected"
        );
    }

    private WorkflowTurn<WorkspaceState> Created(
        WorkflowContext context,
        WorkspaceState state,
        ResourceReply reply
    )
    {
        Invocations.Add("created");
        DuringCreated?.Invoke();
        Validate(state, reply);

        if (ThrowAfterCandidateMutation)
        {
            state.Marker = "changed";
            throw new WorkspaceMethodException();
        }

        return reply.Succeeded
            ? Request(context, state, "activate", "activated")
            : WorkflowTurn.Complete(state with { Phase = "create-refused" });
    }

    private WorkflowTurn<WorkspaceState> Inspected(
        WorkflowContext context,
        WorkspaceState state,
        ResourceReply reply
    )
    {
        Invocations.Add("inspected");
        Validate(state, reply);

        return reply.Succeeded
            ? Request(context, state, "activate", "activated")
            : WorkflowTurn.Complete(state with { Phase = "inspect-refused" });
    }

    private WorkflowTurn<WorkspaceState> Activated(
        WorkflowContext context,
        WorkspaceState state,
        ResourceReply reply
    )
    {
        Invocations.Add("activated");
        Validate(state, reply);

        if (reply.Succeeded)
            return WorkflowTurn.Complete(state with { Phase = "ready" });

        return state.Created
            ? Request(context, state, "release", "released")
            : WorkflowTurn.Complete(state with { Phase = "activation-refused" });
    }

    private WorkflowTurn<WorkspaceState> Released(
        WorkflowContext context,
        WorkspaceState state,
        ResourceReply reply
    )
    {
        Invocations.Add("released");
        Validate(state, reply);

        return reply.Succeeded
            ? WorkflowTurn.Complete(state with { Phase = "compensated" })
            : WorkflowTurn.WaitForInput(state with { Phase = "release-refused" }, "retry-release");
    }

    private WorkflowTurn<WorkspaceState> Retry(
        WorkflowContext context,
        WorkspaceState state,
        RetryRelease signal
    )
    {
        Invocations.Add("retry");
        return Request(context, state, "release", "released");
    }

    private static WorkflowTurn<WorkspaceState> Request(
        WorkflowContext context,
        WorkspaceState state,
        string action,
        string continueAt
    ) =>
        WorkflowTurn.Request(
            state with
            {
                Phase = action,
            },
            OutgoingMessage.FromPayload(
                context.CommandId,
                "resource." + action,
                "resource." + action,
                1,
                new { state.ResourceId },
                Json,
                context.Key.TenantKey,
                context.Key.Id.ToString("D"),
                context.CauseMessageId?.ToString("D")
            ),
            continueAt
        );

    private static void Validate(WorkspaceState state, ResourceReply reply)
    {
        if (state.ResourceId != reply.ResourceId)
            throw new InvalidDataException("Outcome belongs to another business resource.");
    }
}
