namespace Gloaming.Samples.AgentPersistenceDemo;

public sealed class DocumentHead
{
    public string Id { get; init; } = "document";
    public long Version { get; set; } = 1;
    public string SessionId { get; set; } = "";
    public string CheckpointId { get; set; } = "";
    public string RequestId { get; set; } = "";
    public string Proposal { get; set; } = "";
    public string? Accepted { get; set; }
}
