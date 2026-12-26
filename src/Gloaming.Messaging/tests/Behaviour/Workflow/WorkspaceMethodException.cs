namespace Gloaming.Messaging.WorkflowBehaviour;

// A consumer method's own failure, which no library exception can stand in for.
public sealed class WorkspaceMethodException : Exception;
