namespace Gloaming.Agents.Workflows;

/// <summary>Carries a cancellation of a checkpoint write through MAF, which would drop it.</summary>
/// <remarks>
/// A turn takes <see cref="Cancellation"/> out again. Only an <see cref="IWorkflowEventObserver"/>
/// sees this exception, in the <c>WorkflowErrorEvent</c> that reports it.
/// </remarks>
internal sealed class CheckpointWriteCancelledException : Exception
{
    public CheckpointWriteCancelledException(OperationCanceledException cancellation)
        : base("The checkpoint store ended a write with a cancellation.", cancellation)
    {
        Cancellation = cancellation;
    }

    public OperationCanceledException Cancellation { get; }
}
