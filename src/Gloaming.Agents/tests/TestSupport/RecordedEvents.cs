using Gloaming.Agents.Workflows;
using Microsoft.Agents.AI.Workflows;

namespace Gloaming.Agents.TestSupport;

/// <summary>Records every drained workflow event in order.</summary>
public sealed class RecordedEvents : IWorkflowEventObserver
{
    private readonly List<WorkflowEvent> events = [];

    public IReadOnlyList<WorkflowEvent> Events => events;

    public void OnEvent(WorkflowEvent workflowEvent) => events.Add(workflowEvent);
}
