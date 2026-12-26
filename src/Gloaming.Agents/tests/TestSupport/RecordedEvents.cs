using Gloaming.Agents.Workflows;
using Microsoft.Agents.AI.Workflows;

namespace Gloaming.Agents.TestSupport;

/// <summary>Records every drained workflow event in order.</summary>
public sealed class RecordedEvents : IWorkflowEventObserver
{
    private readonly List<WorkflowEvent> _events = [];

    public IReadOnlyList<WorkflowEvent> Events => _events;

    public void OnEvent(WorkflowEvent workflowEvent) => _events.Add(workflowEvent);
}
