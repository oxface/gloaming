using Microsoft.Agents.AI.Workflows;

namespace Gloaming.Agents.Workflows;

/// <summary>
/// Receives each Microsoft Agent Framework workflow event of a turn, in order, before the turn
/// acts on it.
/// </summary>
public interface IWorkflowEventObserver
{
    /// <summary>Handles one workflow event.</summary>
    /// <remarks>
    /// Called synchronously on the thread that reads the events, including for the events of
    /// restoring a checkpoint and for the failure event that ends a failed turn. It must not block
    /// indefinitely; an exception from it aborts the turn and propagates unchanged. When the
    /// checkpoint store ended a write with an <see cref="OperationCanceledException"/>, the event's
    /// exception has that one as its inner exception.
    /// </remarks>
    /// <param name="workflowEvent">The workflow's event.</param>
    void OnEvent(WorkflowEvent workflowEvent);
}
