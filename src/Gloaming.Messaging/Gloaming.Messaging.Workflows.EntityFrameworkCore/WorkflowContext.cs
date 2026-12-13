namespace Gloaming.Messaging.Workflows;

/// <summary>Execution metadata for one uncommitted turn. Returned requests must retain CommandId.</summary>
/// <param name="Key">The instance this turn advances.</param>
/// <param name="CommandId">New identity for this turn; a returned request must use it as its message ID.</param>
/// <param name="CauseMessageId">The message ID of the reply this turn handles, or null when the turn starts the workflow or handles a signal.</param>
public sealed record WorkflowContext(WorkflowKey Key, Guid CommandId, Guid? CauseMessageId);
