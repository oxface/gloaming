namespace Gloaming.Agents.Behaviour;

// The consumer's operation scope admits one partition before its context saves.
public sealed class AdmittedPartition
{
    public string? Key { get; set; } = "demo";
}
