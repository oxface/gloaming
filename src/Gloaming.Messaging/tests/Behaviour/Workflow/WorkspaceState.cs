namespace Gloaming.Messaging.WorkflowBehaviour;

public sealed record WorkspaceState(Guid ResourceId, bool Created, string Phase)
{
    public string? Marker { get; set; }
}
