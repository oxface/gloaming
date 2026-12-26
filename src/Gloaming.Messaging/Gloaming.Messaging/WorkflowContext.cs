namespace Gloaming.Messaging;

/// <summary>Describes the turn that a workflow method is running.</summary>
/// <remarks>A returned request uses <paramref name="CommandId"/> as its message ID.</remarks>
/// <param name="Key">The workflow this turn advances.</param>
/// <param name="CommandId">A new ID for this turn.</param>
/// <param name="CauseMessageId">The message ID of the reply this turn handles, or null when the
/// turn starts the workflow or handles a signal.</param>
public sealed record WorkflowContext(WorkflowKey Key, Guid CommandId, Guid? CauseMessageId);
