using Microsoft.Agents.AI.Workflows;

namespace Gloaming.Agents.Workflows;

/// <summary>Receives every native event a turn drains, in order, before the turn acts on it.</summary>
public interface IWorkflowEventObserver
{
    /// <summary>
    /// Called synchronously on the draining thread, including for restoration events and for the
    /// failure event that ends a failed turn. It must not block indefinitely; an exception from it
    /// aborts the turn and propagates unchanged.
    /// </summary>
    /// <param name="workflowEvent">The drained native event.</param>
    void OnEvent(WorkflowEvent workflowEvent);
}
